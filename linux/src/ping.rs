use std::net::TcpListener;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

use serde_json::json;
use tokio::net::TcpStream;

use crate::models::{PingMethod, PingResult, PingStatus, Profile};
use crate::parser::build_xray_outbound;
use crate::xray::find_xray_bin;

fn free_local_port() -> Option<u16> {
    let listener = TcpListener::bind("127.0.0.1:0").ok()?;
    Some(listener.local_addr().ok()?.port())
}

pub async fn ping_profile(prof: Profile, method: PingMethod, fingerprint: String) -> PingResult {
    match method {
        PingMethod::Tcp => ping_tcp(&prof.host, prof.port).await,
        PingMethod::Icmp => ping_icmp(&prof.host).await,
        PingMethod::ProxyGet => ping_via_proxy(&prof, &fingerprint, false).await,
        PingMethod::ProxyHead => ping_via_proxy(&prof, &fingerprint, true).await,
    }
}

async fn ping_tcp(host: &str, port: u16) -> PingResult {
    if host.is_empty() || port == 0 {
        return PingResult {
            status: PingStatus::Unavailable,
            ms: 0,
        };
    }
    let addr = format!("{}:{}", host, port);
    let start = Instant::now();
    match tokio::time::timeout(Duration::from_secs(4), TcpStream::connect(&addr)).await {
        Ok(Ok(_)) => PingResult {
            status: PingStatus::Ok,
            ms: start.elapsed().as_millis().max(1) as u32,
        },
        Ok(Err(_)) => PingResult {
            status: PingStatus::Unavailable,
            ms: 0,
        },
        Err(_) => PingResult {
            status: PingStatus::Timeout,
            ms: 0,
        },
    }
}

async fn ping_icmp(host: &str) -> PingResult {
    let clean_host = host.trim().trim_matches(|c| c == '[' || c == ']');
    if clean_host.is_empty() {
        return PingResult {
            status: PingStatus::Unavailable,
            ms: 0,
        };
    }
    let host = clean_host.to_string();
    tokio::task::spawn_blocking(move || {
        let start = Instant::now();
        let out = Command::new("ping")
            .args(["-c", "1", "-W", "2", &host])
            .output();
        match out {
            Ok(o) if o.status.success() => {
                let txt = String::from_utf8_lossy(&o.stdout);
                let ms = txt
                    .split("time=")
                    .nth(1)
                    .and_then(|s| s.split_whitespace().next())
                    .and_then(|s| s.parse::<f64>().ok())
                    .map(|v| v.round().max(1.0) as u32)
                    .unwrap_or_else(|| start.elapsed().as_millis().max(1) as u32);
                PingResult {
                    status: PingStatus::Ok,
                    ms,
                }
            }
            _ => PingResult {
                status: PingStatus::Timeout,
                ms: 0,
            },
        }
    })
    .await
    .unwrap_or(PingResult {
        status: PingStatus::Unavailable,
        ms: 0,
    })
}

async fn ping_via_proxy(prof: &Profile, fingerprint: &str, use_head: bool) -> PingResult {
    let bin = match find_xray_bin() {
        Some(b) => b,
        None => {
            return PingResult {
                status: PingStatus::Error("No xray".into()),
                ms: 0,
            };
        }
    };
    let port = match free_local_port() {
        Some(p) => p,
        None => {
            return PingResult {
                status: PingStatus::Unavailable,
                ms: 0,
            };
        }
    };

    let cfg = if prof.is_json {
        let mut v: serde_json::Value = match serde_json::from_str(&prof.source) {
            Ok(v) => v,
            Err(_) => {
                return PingResult {
                    status: PingStatus::Error("Bad JSON".into()),
                    ms: 0,
                };
            }
        };
        v["log"] = json!({ "loglevel": "none" });
        v["inbounds"] = json!([{
            "tag": "probe-in",
            "protocol": "http",
            "listen": "127.0.0.1",
            "port": port
        }]);
        v
    } else {
        let out = match build_xray_outbound(prof, fingerprint) {
            Ok(o) => o,
            Err(e) => {
                return PingResult {
                    status: PingStatus::Error(e),
                    ms: 0,
                };
            }
        };
        json!({
            "log": { "loglevel": "none" },
            "inbounds": [{
                "tag": "probe-in",
                "protocol": "http",
                "listen": "127.0.0.1",
                "port": port
            }],
            "outbounds": [out]
        })
    };

    let tmp_path = std::env::temp_dir().join(format!("v2crack-probe-{}.json", port));
    if std::fs::write(&tmp_path, cfg.to_string()).is_err() {
        return PingResult {
            status: PingStatus::Unavailable,
            ms: 0,
        };
    }

    let asset_dir = bin.parent().map(|p| p.to_path_buf()).unwrap_or_default();
    let child = match Command::new(&bin)
        .env("XRAY_LOCATION_ASSET", &asset_dir)
        .args(["run", "-c"])
        .arg(&tmp_path)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
    {
        Ok(c) => c,
        Err(_) => {
            let _ = std::fs::remove_file(&tmp_path);
            return PingResult {
                status: PingStatus::Error("Spawn fail".into()),
                ms: 0,
            };
        }
    };

    struct ProbeGuard {
        child: std::process::Child,
        path: std::path::PathBuf,
    }
    impl Drop for ProbeGuard {
        fn drop(&mut self) {
            let _ = self.child.kill();
            let _ = self.child.wait();
            let _ = std::fs::remove_file(&self.path);
        }
    }
    let mut guard = ProbeGuard { child, path: tmp_path };

    // Wait until local probe port accepts TCP (up to 2.5s), bail out immediately if xray exits
    let mut ready = false;
    let mut exited = false;
    for _ in 0..25 {
        if let Ok(Some(_)) = guard.child.try_wait() {
            exited = true;
            break;
        }
        if TcpStream::connect(format!("127.0.0.1:{}", port)).await.is_ok() {
            ready = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }

    if exited {
        return PingResult {
            status: PingStatus::Error("Core exited".into()),
            ms: 0,
        };
    }

    let result = if !ready {
        PingResult {
            status: PingStatus::Timeout,
            ms: 0,
        }
    } else {
        let proxy = reqwest::Proxy::all(format!("http://127.0.0.1:{}", port)).ok();
        let client = proxy.and_then(|p| {
            reqwest::Client::builder()
                .proxy(p)
                .http1_only()
                .timeout(Duration::from_secs(6))
                .build()
                .ok()
        });
        if let Some(c) = client {
            let mut out = PingResult {
                status: PingStatus::Timeout,
                ms: 0,
            };
            for url in [
                "https://cp.cloudflare.com/generate_204",
                "https://www.gstatic.com/generate_204",
            ] {
                let start = Instant::now();
                let req = if use_head { c.head(url) } else { c.get(url) };
                match req.send().await {
                    Ok(r) if r.status().as_u16() < 500 => {
                        out = PingResult {
                            status: PingStatus::Ok,
                            ms: start.elapsed().as_millis().max(1) as u32,
                        };
                        break;
                    }
                    Ok(_) => {
                        out = PingResult {
                            status: PingStatus::Unavailable,
                            ms: 0,
                        };
                    }
                    Err(_) => {
                        out = PingResult {
                            status: PingStatus::Timeout,
                            ms: 0,
                        };
                    }
                }
            }
            out
        } else {
            PingResult {
                status: PingStatus::Unavailable,
                ms: 0,
            }
        }
    };

    drop(guard);
    result
}
