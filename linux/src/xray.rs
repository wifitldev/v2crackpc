use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};

use serde_json::{json, Value};

use crate::models::{AppSettings, Profile, ProxyMode};
use crate::parser::build_xray_outbound;
use crate::storage;

pub fn find_xray_bin() -> Option<PathBuf> {
    let mut candidates = vec![
        storage::config_dir().join("bin").join("xray"),
        PathBuf::from("/opt/v2crack/bin/xray"),
        PathBuf::from("/usr/local/bin/xray"),
        PathBuf::from("/usr/bin/xray"),
    ];
    if let Ok(exe) = std::env::current_exe() {
        if let Some(parent) = exe.parent() {
            candidates.insert(0, parent.join("xray"));
            candidates.insert(1, parent.join("bin").join("xray"));
        }
    }
    candidates.into_iter().find(|p| p.is_file())
}

#[allow(dead_code)]
pub fn xray_version() -> Option<String> {
    let bin = find_xray_bin()?;
    let out = Command::new(bin).arg("version").output().ok()?;
    let text = String::from_utf8_lossy(&out.stdout);
    text.lines().next().map(|s| s.trim().to_string())
}

fn parse_routing_rules(text: &str) -> Result<Vec<(String, String, String)>, String> {
    let mut out = Vec::new();
    for (idx, raw) in text.lines().enumerate() {
        let line = raw.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let mut parts = line.split_whitespace();
        let action = parts.next().unwrap_or("").to_lowercase();
        let kind = parts.next().unwrap_or("").to_lowercase();
        let rest: Vec<&str> = parts.collect();
        let value = rest.join(" ");
        if !matches!(action.as_str(), "vpn" | "direct" | "block")
            || !matches!(kind.as_str(), "domain" | "ip" | "process")
            || value.is_empty()
        {
            return Err(format!(
                "Invalid routing rule on line {}: expected '<vpn|direct|block> <domain|ip|process> <value>'",
                idx + 1
            ));
        }
        out.push((action, kind, value));
    }
    Ok(out)
}

fn apply_json_fingerprint(cfg: &mut Value, fp: &str) {
    if fp.is_empty() || fp == "profile" {
        return;
    }
    if let Some(obs) = cfg.get_mut("outbounds").and_then(|v| v.as_array_mut()) {
        for ob in obs {
            if let Some(rs) = ob.pointer_mut("/streamSettings/realitySettings") {
                if let Some(obj) = rs.as_object_mut() {
                    obj.insert("fingerprint".into(), json!(fp));
                }
            }
        }
    }
}

pub fn build_runtime_config(prof: &Profile, settings: &AppSettings) -> Result<Value, String> {
    let user_rules = parse_routing_rules(&settings.routing_rules)?;
    let log_level = if settings.debug_logs { "debug" } else { "warning" };

    let socks_port = if settings.socks_port == settings.http_port {
        if settings.http_port < 65535 { settings.http_port + 1 } else { 10808 }
    } else {
        settings.socks_port
    };

    let mut inbounds = vec![
        json!({
            "tag": "http-in",
            "protocol": "http",
            "listen": "127.0.0.1",
            "port": settings.http_port,
            "sniffing": { "enabled": true, "destOverride": ["http", "tls", "quic"] }
        }),
        json!({
            "tag": "socks-in",
            "protocol": "socks",
            "listen": "127.0.0.1",
            "port": socks_port,
            "settings": { "udp": true },
            "sniffing": { "enabled": true, "destOverride": ["http", "tls", "quic"] }
        }),
    ];

    if settings.mode == ProxyMode::Tun {
        inbounds.push(json!({
            "tag": "tun-in",
            "protocol": "tun",
            "settings": {
                "name": "v2crack0",
                "MTU": 1500
            },
            "sniffing": { "enabled": true, "destOverride": ["http", "tls", "quic"], "routeOnly": true }
        }));
    }

    if prof.is_json {
        let mut cfg: Value = serde_json::from_str(&prof.source)
            .map_err(|_| "Failed to parse JSON profile.".to_string())?;
        apply_json_fingerprint(&mut cfg, &settings.fingerprint);
        cfg["log"] = json!({ "loglevel": log_level });
        cfg["inbounds"] = json!(inbounds);

        // In TUN mode, mark all non-blackhole outbounds with 255 to avoid routing loops
        if settings.mode == ProxyMode::Tun {
            if let Some(obs) = cfg.get_mut("outbounds").and_then(|v| v.as_array_mut()) {
                for ob in obs {
                    let is_bh = ob.get("protocol").and_then(|p| p.as_str()) == Some("blackhole");
                    if !is_bh && ob.is_object() {
                        if !ob.get("streamSettings").map(|v| v.is_object()).unwrap_or(false) {
                            ob["streamSettings"] = json!({});
                        }
                        if !ob["streamSettings"].get("sockopt").map(|v| v.is_object()).unwrap_or(false) {
                            ob["streamSettings"]["sockopt"] = json!({});
                        }
                        ob["streamSettings"]["sockopt"]["mark"] = json!(255);
                    }
                }
            }
        }

        // Apply user routing rules on top of JSON profile
        if let Some(obs) = cfg.get_mut("outbounds").and_then(|v| v.as_array_mut()) {
            let mut direct_tag = obs
                .iter()
                .find(|o| o.get("protocol").and_then(|p| p.as_str()) == Some("freedom"))
                .and_then(|o| o.get("tag").and_then(|t| t.as_str()))
                .map(|s| s.to_string());
            let mut block_tag = obs
                .iter()
                .find(|o| o.get("protocol").and_then(|p| p.as_str()) == Some("blackhole"))
                .and_then(|o| o.get("tag").and_then(|t| t.as_str()))
                .map(|s| s.to_string());
            let proxy_tag = obs
                .iter()
                .find(|o| {
                    let p = o.get("protocol").and_then(|x| x.as_str()).unwrap_or("");
                    !matches!(p, "freedom" | "blackhole" | "dns" | "")
                })
                .and_then(|o| o.get("tag").and_then(|t| t.as_str()))
                .map(|s| s.to_string());

            if direct_tag.is_none() {
                direct_tag = Some("v2c-direct".into());
                obs.push(json!({ "tag": "v2c-direct", "protocol": "freedom", "settings": {} }));
            }
            if block_tag.is_none() {
                block_tag = Some("v2c-block".into());
                obs.push(json!({ "tag": "v2c-block", "protocol": "blackhole", "settings": {} }));
            }

            let d_tag = direct_tag.unwrap();
            let b_tag = block_tag.unwrap();
            let balancer_tag = cfg
                .pointer("/routing/balancers/0/tag")
                .and_then(|v| v.as_str())
                .map(|s| s.to_string());

            if !user_rules.is_empty() || settings.routing_local {
                if !cfg.get("routing").map(|v| v.is_object()).unwrap_or(false) {
                    cfg["routing"] = json!({});
                }
                if settings.routing_strategy != "profile" {
                    cfg["routing"]["domainStrategy"] = json!(settings.routing_strategy);
                }
                let mut prepend = Vec::new();
                for (action, kind, val) in user_rules {
                    let mut entry = json!({ "type": "field" });
                    if kind == "domain" {
                        entry["domain"] = json!([val]);
                    } else if kind == "process" {
                        entry["process"] = json!([val]);
                    } else {
                        entry["ip"] = json!([val]);
                    }
                    match action.as_str() {
                        "direct" => entry["outboundTag"] = json!(d_tag),
                        "block" => entry["outboundTag"] = json!(b_tag),
                        _ => {
                            if let Some(ref bt) = balancer_tag {
                                entry["balancerTag"] = json!(bt);
                            } else if let Some(ref pt) = proxy_tag {
                                entry["outboundTag"] = json!(pt);
                            } else {
                                continue;
                            }
                        }
                    }
                    prepend.push(entry);
                }
                if settings.routing_local {
                    prepend.push(json!({
                        "type": "field",
                        "ip": ["geoip:private"],
                        "outboundTag": d_tag
                    }));
                }
                let existing = cfg
                    .pointer("/routing/rules")
                    .and_then(|v| v.as_array())
                    .cloned()
                    .unwrap_or_default();
                prepend.extend(existing);
                cfg["routing"]["rules"] = json!(prepend);
            }
        }
        return Ok(cfg);
    }

    let mut proxy_out = build_xray_outbound(prof, &settings.fingerprint)?;
    let mut direct_out = json!({ "tag": "direct", "protocol": "freedom", "settings": {} });
    if settings.mode == ProxyMode::Tun {
        for ob in [&mut proxy_out, &mut direct_out] {
            if !ob.get("streamSettings").map(|v| v.is_object()).unwrap_or(false) {
                ob["streamSettings"] = json!({});
            }
            if !ob["streamSettings"].get("sockopt").map(|v| v.is_object()).unwrap_or(false) {
                ob["streamSettings"]["sockopt"] = json!({});
            }
            ob["streamSettings"]["sockopt"]["mark"] = json!(255);
        }
    }
    let mut rules = Vec::new();
    for (action, kind, val) in user_rules {
        let tag = match action.as_str() {
            "direct" => "direct",
            "block" => "block",
            _ => "proxy",
        };
        if kind == "domain" {
            rules.push(json!({ "type": "field", "domain": [val], "outboundTag": tag }));
        } else if kind == "process" {
            rules.push(json!({ "type": "field", "process": [val], "outboundTag": tag }));
        } else {
            rules.push(json!({ "type": "field", "ip": [val], "outboundTag": tag }));
        }
    }
    if settings.routing_local {
        rules.push(json!({ "type": "field", "ip": ["geoip:private"], "outboundTag": "direct" }));
    }
    let default_tag = match settings.routing_mode.as_str() {
        "direct" => "direct",
        "block" => "block",
        _ => "proxy",
    };
    rules.push(json!({ "type": "field", "network": "tcp,udp", "outboundTag": default_tag }));

    let strategy = if settings.routing_strategy == "profile" {
        "IPIfNonMatch"
    } else {
        &settings.routing_strategy
    };

    Ok(json!({
        "log": { "loglevel": log_level },
        "inbounds": inbounds,
        "outbounds": [
            proxy_out,
            direct_out,
            { "tag": "block", "protocol": "blackhole", "settings": {} }
        ],
        "routing": {
            "domainStrategy": strategy,
            "rules": rules
        }
    }))
}

pub fn spawn_xray(config_path: &Path, tun_mode: bool) -> Result<Child, String> {
    let bin = find_xray_bin().ok_or_else(|| {
        "Xray binary not found. Place 'xray' in ~/.config/v2crack/bin/xray or /usr/local/bin/xray."
            .to_string()
    })?;

    let asset_dir = bin
        .parent()
        .map(|p| p.to_path_buf())
        .unwrap_or_else(|| storage::config_dir().join("bin"));

    // Validate config first
    let test = Command::new(&bin)
        .env("XRAY_LOCATION_ASSET", &asset_dir)
        .args(["run", "-test", "-c"])
        .arg(config_path)
        .output()
        .map_err(|e| format!("Failed to run xray -test: {}", e))?;
    if !test.status.success() {
        let err = String::from_utf8_lossy(&test.stderr);
        return Err(format!("Xray config error: {}", err.trim()));
    }

    let mut cmd = if tun_mode {
        let helper_path = PathBuf::from("/tmp/v2crack-tun.sh");
        let helper_script = format!(
            r#"#!/bin/sh
set -e
echo $$ > /run/v2crack-tun.pid
cleanup() {{
    ip rule del to 127.0.0.0/8 lookup local pref 80 2>/dev/null || true
    ip rule del lookup main suppress_prefixlength 0 pref 90 2>/dev/null || true
    ip rule del not fwmark 0xff lookup 100 pref 100 2>/dev/null || true
    ip route flush table 100 2>/dev/null || true
    if [ -n "$XRAY_PID" ]; then kill "$XRAY_PID" 2>/dev/null || true; fi
    rm -f /run/v2crack-tun.pid
}}
trap cleanup TERM INT EXIT
pkill -f '{bin} run -c {cfg}' 2>/dev/null || true
XRAY_LOCATION_ASSET='{asset}' '{bin}' run -c '{cfg}' &
XRAY_PID=$!
i=0
while [ $i -lt 40 ]; do
    ip link show v2crack0 >/dev/null 2>&1 && break
    sleep 0.15
    i=$((i+1))
done
ip link set dev v2crack0 up 2>/dev/null || true
ip addr replace 172.22.78.1/30 dev v2crack0 2>/dev/null || true
ip rule del to 127.0.0.0/8 lookup local pref 80 2>/dev/null || true
ip rule del lookup main suppress_prefixlength 0 pref 90 2>/dev/null || true
ip rule del not fwmark 0xff lookup 100 pref 100 2>/dev/null || true
ip rule add to 127.0.0.0/8 lookup local pref 80
ip rule add lookup main suppress_prefixlength 0 pref 90
ip rule add not fwmark 0xff lookup 100 pref 100
ip route replace default dev v2crack0 table 100
wait $XRAY_PID
"#,
            bin = bin.display(),
            cfg = config_path.display(),
            asset = asset_dir.display()
        );
        std::fs::write(&helper_path, helper_script)
            .map_err(|e| format!("Failed to write TUN helper: {}", e))?;
        let mut c = Command::new("pkexec");
        c.args(["/bin/sh", "/tmp/v2crack-tun.sh"]);
        c
    } else {
        let mut c = Command::new(&bin);
        c.env("XRAY_LOCATION_ASSET", &asset_dir)
            .args(["run", "-c"])
            .arg(config_path);
        c
    };

    let log_file = std::fs::File::create("/tmp/v2crack-xray.log").ok();
    if let Some(f) = log_file {
        if let Ok(f2) = f.try_clone() {
            cmd.stdout(Stdio::from(f)).stderr(Stdio::from(f2));
        }
    } else {
        cmd.stdout(Stdio::null()).stderr(Stdio::null());
    }

    cmd.stdin(Stdio::null())
        .spawn()
        .map_err(|e| format!("Failed to launch xray: {}", e))
}

pub fn has_orphan_tun() -> bool {
    Path::new("/run/v2crack-tun.pid").exists() || Path::new("/sys/class/net/v2crack0").exists()
}

pub fn stop_tun_helper() {
    let pid_opt = std::fs::read_to_string("/run/v2crack-tun.pid")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|p| !p.is_empty() && p.chars().all(|c| c.is_ascii_digit()));
    if pid_opt.is_none() && !Path::new("/sys/class/net/v2crack0").exists() {
        return;
    }
    let kill_cmd = match pid_opt {
        Some(pid) => format!("kill -TERM {} 2>/dev/null || true; ", pid),
        None => String::new(),
    };
    let script = format!(
        "{}ip rule del to 127.0.0.0/8 lookup local pref 80 2>/dev/null || true; \
         ip rule del lookup main suppress_prefixlength 0 pref 90 2>/dev/null || true; \
         ip rule del not fwmark 0xff lookup 100 pref 100 2>/dev/null || true; \
         ip route flush table 100 2>/dev/null || true; \
         ip link del v2crack0 2>/dev/null || true; \
         rm -f /run/v2crack-tun.pid",
        kill_cmd
    );
    let _ = Command::new("pkexec")
        .args(["/bin/sh", "-c", &script])
        .status();
}

pub async fn check_external_ip(via_proxy_port: Option<u16>) -> Result<(String, String), String> {
    let mut builder = reqwest::Client::builder().timeout(std::time::Duration::from_secs(8));
    if let Some(port) = via_proxy_port {
        let proxy = reqwest::Proxy::all(format!("http://127.0.0.1:{}", port))
            .map_err(|e| e.to_string())?;
        builder = builder.proxy(proxy);
    }
    let client = builder.build().map_err(|e| e.to_string())?;
    if let Ok(resp) = client.get("https://ipinfo.io/json").send().await {
        if let Ok(body) = resp.text().await {
            if let Ok(v) = serde_json::from_str::<Value>(&body) {
                if let Some(ip) = v.get("ip").and_then(|x| x.as_str()) {
                    let cc = v.get("country").and_then(|x| x.as_str()).unwrap_or("").to_string();
                    return Ok((ip.to_string(), cc));
                }
            }
        }
    }
    let resp = client
        .get("https://api.ipify.org")
        .send()
        .await
        .map_err(|e| format!("IP check failed: {}", e))?;
    let ip = resp.text().await.map_err(|e| e.to_string())?;
    Ok((ip.trim().to_string(), String::new()))
}
