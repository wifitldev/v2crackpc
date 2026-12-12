use std::collections::HashMap;

use base64::engine::general_purpose::{STANDARD, STANDARD_NO_PAD, URL_SAFE, URL_SAFE_NO_PAD};
use base64::Engine;
use serde_json::{json, Value};
use url::Url;

use crate::models::Profile;

pub fn b64_decode_flex(input: &str) -> Option<String> {
    let cleaned: String = input.chars().filter(|c| !c.is_whitespace()).collect();
    if cleaned.is_empty() {
        return None;
    }
    for eng in [&STANDARD, &STANDARD_NO_PAD, &URL_SAFE, &URL_SAFE_NO_PAD] {
        if let Ok(bytes) = eng.decode(&cleaned) {
            if let Ok(s) = String::from_utf8(bytes) {
                return Some(s);
            }
        }
    }
    None
}

fn percent_decode(s: &str) -> String {
    url::form_urlencoded::parse(format!("k={}", s).as_bytes())
        .next()
        .map(|(_, v)| v.into_owned())
        .unwrap_or_else(|| s.to_string())
}

fn parse_query(u: &Url) -> HashMap<String, String> {
    u.query_pairs()
        .map(|(k, v)| (k.to_lowercase(), v.into_owned()))
        .collect()
}

pub fn parse_single_link(raw: &str, group_id: &str, sub_id: Option<String>, order: usize) -> Option<Profile> {
    let line = raw.trim();
    if line.is_empty() || line.starts_with('#') {
        return None;
    }

    // Raw JSON Xray config
    if line.starts_with('{') {
        let cfg: Value = serde_json::from_str(line).ok()?;
        let outbounds = cfg.get("outbounds")?.as_array()?;
        if outbounds.is_empty() {
            return None;
        }
        let name = cfg
            .get("remarks")
            .and_then(|v| v.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "JSON Config".into());
        let first = outbounds
            .iter()
            .find(|ob| {
                let p = ob.get("protocol").and_then(|v| v.as_str()).unwrap_or("");
                !matches!(p, "freedom" | "blackhole" | "dns" | "")
            })
            .unwrap_or(&outbounds[0]);
        let proto = first
            .get("protocol")
            .and_then(|v| v.as_str())
            .unwrap_or("json")
            .to_lowercase();
        let security = first
            .pointer("/streamSettings/security")
            .and_then(|v| v.as_str())
            .unwrap_or("none")
            .to_lowercase();
        let transport = first
            .pointer("/streamSettings/network")
            .and_then(|v| v.as_str())
            .unwrap_or("tcp")
            .to_lowercase();
        let host = first
            .pointer("/settings/vnext/0/address")
            .or_else(|| first.pointer("/settings/servers/0/address"))
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let port = first
            .pointer("/settings/vnext/0/port")
            .or_else(|| first.pointer("/settings/servers/0/port"))
            .and_then(|v| v.as_u64())
            .unwrap_or(443) as u16;

        return Some(Profile {
            id: uuid::Uuid::new_v4().to_string(),
            name,
            group: group_id.into(),
            protocol: proto,
            host,
            port,
            security,
            transport,
            source: line.into(),
            is_json: true,
            pinned: false,
            sub_order: order,
            subscription: sub_id,
        });
    }

    // VMess base64 JSON
    if let Some(rest) = line.strip_prefix("vmess://") {
        let decoded = b64_decode_flex(rest)?;
        let v: Value = serde_json::from_str(&decoded).ok()?;
        let host = v.get("add")?.as_str()?.trim().to_string();
        let port = match v.get("port")? {
            Value::Number(n) => n.as_u64()? as u16,
            Value::String(s) => s.trim().parse().ok()?,
            _ => return None,
        };
        let name = v
            .get("ps")
            .and_then(|x| x.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| format!("{}:{}", host, port));
        let security = v
            .get("tls")
            .and_then(|x| x.as_str())
            .filter(|s| !s.is_empty())
            .unwrap_or("none")
            .to_lowercase();
        let transport = v
            .get("net")
            .and_then(|x| x.as_str())
            .filter(|s| !s.is_empty())
            .unwrap_or("tcp")
            .to_lowercase();

        return Some(Profile {
            id: uuid::Uuid::new_v4().to_string(),
            name,
            group: group_id.into(),
            protocol: "vmess".into(),
            host,
            port,
            security,
            transport,
            source: line.into(),
            is_json: false,
            pinned: false,
            sub_order: order,
            subscription: sub_id,
        });
    }

    // Standard URI schemes: vless, trojan, ss, wireguard, hysteria2, hy2
    let lower = line.to_lowercase();
    let proto = if lower.starts_with("vless://") {
        "vless"
    } else if lower.starts_with("trojan://") {
        "trojan"
    } else if lower.starts_with("ss://") {
        "shadowsocks"
    } else if lower.starts_with("wireguard://") {
        "wireguard"
    } else if lower.starts_with("hysteria2://") || lower.starts_with("hy2://") {
        "hysteria2"
    } else {
        return None;
    };

    // Handle legacy ss://base64(method:pass@host:port)#name
    let parse_url_str = if proto == "shadowsocks" {
        let after = &line[5..];
        let (main_part, frag) = match after.split_once('#') {
            Some((a, b)) => (a, Some(b)),
            None => (after, None),
        };
        if !main_part.contains('@') {
            let dec = b64_decode_flex(main_part)?;
            match frag {
                Some(f) => format!("ss://{}#{}", dec, f),
                None => format!("ss://{}", dec),
            }
        } else {
            line.to_string()
        }
    } else {
        line.to_string()
    };

    let u = Url::parse(&parse_url_str).ok()?;
    let host = u.host_str()?.to_string();
    let port = u.port().unwrap_or(443);
    let q = parse_query(&u);

    let name = u
        .fragment()
        .map(percent_decode)
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| format!("{}:{}", host, port));

    let security = match proto {
        "hysteria2" => "tls".into(),
        "wireguard" => "noise".into(),
        _ => q
            .get("security")
            .cloned()
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| if proto == "trojan" { "tls".into() } else { "none".into() }),
    };

    let transport = match proto {
        "hysteria2" | "wireguard" => "udp".into(),
        _ => q
            .get("type")
            .cloned()
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "tcp".into()),
    };

    Some(Profile {
        id: uuid::Uuid::new_v4().to_string(),
        name,
        group: group_id.into(),
        protocol: proto.into(),
        host,
        port,
        security: security.to_lowercase(),
        transport: transport.to_lowercase(),
        source: line.into(),
        is_json: false,
        pinned: false,
        sub_order: order,
        subscription: sub_id,
    })
}

pub fn parse_import_payload(text: &str, group_id: &str, sub_id: Option<String>) -> (Vec<Profile>, usize) {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return (Vec::new(), 0);
    }

    // Single JSON document
    if trimmed.starts_with('{') {
        if let Some(p) = parse_single_link(trimmed, group_id, sub_id.clone(), 0) {
            return (vec![p], 0);
        }
    }

    // JSON array of configs
    if trimmed.starts_with('[') {
        if let Ok(Value::Array(items)) = serde_json::from_str::<Value>(trimmed) {
            let mut out = Vec::new();
            let mut skipped = 0;
            for (idx, item) in items.into_iter().enumerate() {
                if let Ok(s) = serde_json::to_string(&item) {
                    if let Some(p) = parse_single_link(&s, group_id, sub_id.clone(), idx) {
                        out.push(p);
                        continue;
                    }
                }
                skipped += 1;
            }
            return (out, skipped);
        }
    }

    // Check if whole payload is base64-encoded subscription
    let content = if !trimmed.contains("://") && !trimmed.contains('{') {
        b64_decode_flex(trimmed).unwrap_or_else(|| trimmed.to_string())
    } else {
        trimmed.to_string()
    };

    let mut out = Vec::new();
    let mut skipped = 0;
    for (idx, line) in content.lines().enumerate() {
        let l = line.trim();
        if l.is_empty() || l.starts_with('#') {
            continue;
        }
        if let Some(p) = parse_single_link(l, group_id, sub_id.clone(), idx) {
            out.push(p);
        } else {
            skipped += 1;
        }
    }
    (out, skipped)
}

/// Build an Xray outbound JSON object from a URI profile (VLESS/VMess/Trojan/SS/WG/Hysteria2).
pub fn build_xray_outbound(prof: &Profile, fingerprint: &str) -> Result<Value, String> {
    if prof.is_json {
        return Err("JSON profile handled directly".into());
    }

    let fp = if fingerprint == "profile" || fingerprint.is_empty() {
        None
    } else {
        Some(fingerprint.to_string())
    };

    if prof.protocol == "vmess" {
        let rest = prof
            .source
            .strip_prefix("vmess://")
            .ok_or("Invalid vmess URI")?;
        let dec = b64_decode_flex(rest).ok_or("Invalid vmess base64")?;
        let v: Value = serde_json::from_str(&dec).map_err(|e| e.to_string())?;
        let id = v.get("id").and_then(|x| x.as_str()).unwrap_or("");
        let aid = v.get("aid").and_then(|x| x.as_u64()).unwrap_or(0);
        let scy = v.get("scy").and_then(|x| x.as_str()).unwrap_or("auto");
        let net = v.get("net").and_then(|x| x.as_str()).unwrap_or("tcp");
        let tls = v.get("tls").and_then(|x| x.as_str()).unwrap_or("");
        let sni = v
            .get("sni")
            .or_else(|| v.get("host"))
            .and_then(|x| x.as_str())
            .unwrap_or(&prof.host);
        let path = v.get("path").and_then(|x| x.as_str()).unwrap_or("/");
        let host_hdr = v.get("host").and_then(|x| x.as_str()).unwrap_or("");

        let mut stream = json!({ "network": net });
        if tls == "tls" {
            stream["security"] = json!("tls");
            stream["tlsSettings"] = json!({
                "serverName": sni,
                "fingerprint": fp.as_deref().unwrap_or("firefox")
            });
        }
        if net == "ws" {
            stream["wsSettings"] = json!({
                "path": path,
                "host": host_hdr
            });
        } else if net == "grpc" {
            stream["grpcSettings"] = json!({ "serviceName": path });
        }

        return Ok(json!({
            "tag": "proxy",
            "protocol": "vmess",
            "settings": {
                "vnext": [{
                    "address": prof.host,
                    "port": prof.port,
                    "users": [{
                        "id": id,
                        "alterId": aid,
                        "security": scy
                    }]
                }]
            },
            "streamSettings": stream
        }));
    }

    let u = Url::parse(&prof.source).map_err(|e| e.to_string())?;
    let q = parse_query(&u);
    let user = percent_decode(u.username());

    let mut stream = json!({
        "network": prof.transport
    });

    // Security settings
    let sni = q
        .get("sni")
        .or_else(|| q.get("peer"))
        .cloned()
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| prof.host.clone());
    let use_fp = fp
        .or_else(|| q.get("fp").cloned().filter(|s| !s.is_empty()))
        .unwrap_or_else(|| "firefox".into());

    if prof.security == "tls" {
        let mut tls_obj = json!({
            "serverName": sni,
            "fingerprint": use_fp,
            "allowInsecure": q.get("allowinsecure").map(|v| v == "1" || v == "true").unwrap_or(false)
                || q.get("insecure").map(|v| v == "1" || v == "true").unwrap_or(false)
        });
        if let Some(alpn) = q.get("alpn").filter(|s| !s.is_empty()) {
            let list: Vec<&str> = alpn.split(',').map(|s| s.trim()).filter(|s| !s.is_empty()).collect();
            if !list.is_empty() {
                tls_obj["alpn"] = json!(list);
            }
        }
        stream["security"] = json!("tls");
        stream["tlsSettings"] = tls_obj;
    } else if prof.security == "reality" {
        stream["security"] = json!("reality");
        stream["realitySettings"] = json!({
            "serverName": sni,
            "fingerprint": use_fp,
            "publicKey": q.get("pbk").cloned().unwrap_or_default(),
            "shortId": q.get("sid").cloned().unwrap_or_default(),
            "spiderX": q.get("spx").cloned().unwrap_or_default()
        });
    }

    // Transport settings
    match prof.transport.as_str() {
        "ws" => {
            stream["wsSettings"] = json!({
                "path": q.get("path").cloned().unwrap_or_else(|| "/".into()),
                "host": q.get("host").cloned().unwrap_or_default()
            });
        }
        "grpc" => {
            stream["grpcSettings"] = json!({
                "serviceName": q.get("servicename").or_else(|| q.get("path")).cloned().unwrap_or_default(),
                "multiMode": q.get("mode").map(|m| m == "multi").unwrap_or(false)
            });
        }
        "xhttp" | "splithttp" => {
            let mut xh = json!({
                "path": q.get("path").cloned().unwrap_or_else(|| "/".into()),
                "host": q.get("host").cloned().unwrap_or_default(),
                "mode": q.get("mode").cloned().unwrap_or_else(|| "auto".into())
            });
            if let Some(extra_raw) = q.get("extra").filter(|s| !s.is_empty()) {
                if let Ok(extra_val) = serde_json::from_str::<Value>(extra_raw) {
                    xh["extra"] = extra_val;
                }
            }
            stream["network"] = json!("xhttp");
            stream["xhttpSettings"] = xh;
        }
        "httpupgrade" => {
            stream["httpupgradeSettings"] = json!({
                "path": q.get("path").cloned().unwrap_or_else(|| "/".into()),
                "host": q.get("host").cloned().unwrap_or_default()
            });
        }
        _ => {}
    }

    match prof.protocol.as_str() {
        "vless" => {
            let mut usr = json!({
                "id": user,
                "encryption": q.get("encryption").cloned().filter(|s| !s.is_empty()).unwrap_or_else(|| "none".into())
            });
            if let Some(flow) = q.get("flow").filter(|s| !s.is_empty()) {
                usr["flow"] = json!(flow);
            }
            Ok(json!({
                "tag": "proxy",
                "protocol": "vless",
                "settings": {
                    "vnext": [{
                        "address": prof.host,
                        "port": prof.port,
                        "users": [usr]
                    }]
                },
                "streamSettings": stream
            }))
        }
        "trojan" => Ok(json!({
            "tag": "proxy",
            "protocol": "trojan",
            "settings": {
                "servers": [{
                    "address": prof.host,
                    "port": prof.port,
                    "password": user
                }]
            },
            "streamSettings": stream
        })),
        "shadowsocks" => {
            let (method, password) = if let Some(pass) = u.password() {
                (user, percent_decode(pass))
            } else if let Some(dec) = b64_decode_flex(&user) {
                match dec.split_once(':') {
                    Some((m, p)) => (m.to_string(), p.to_string()),
                    None => ("aes-256-gcm".into(), dec),
                }
            } else {
                ("aes-256-gcm".into(), user)
            };
            Ok(json!({
                "tag": "proxy",
                "protocol": "shadowsocks",
                "settings": {
                    "servers": [{
                        "address": prof.host,
                        "port": prof.port,
                        "method": method,
                        "password": password
                    }]
                }
            }))
        }
        "hysteria2" => {
            let mut hy_stream = json!({
                "network": "hysteria",
                "security": "tls",
                "tlsSettings": {
                    "serverName": sni,
                    "alpn": ["h3"],
                    "allowInsecure": q.get("insecure").map(|v| v == "1" || v == "true").unwrap_or(false)
                },
                "hysteriaSettings": {
                    "version": 2,
                    "auth": user
                }
            });
            if let Some(obfs) = q.get("obfs").filter(|s| s.eq_ignore_ascii_case("salamander")) {
                if let Some(obfs_pw) = q.get("obfs-password") {
                    hy_stream["udpmasks"] = json!([{
                        "type": obfs.to_lowercase(),
                        "settings": { "password": obfs_pw }
                    }]);
                }
            }
            Ok(json!({
                "tag": "proxy",
                "protocol": "hysteria",
                "settings": {
                    "version": 2,
                    "address": prof.host,
                    "port": prof.port
                },
                "streamSettings": hy_stream
            }))
        }
        _ => Err(format!("Unsupported protocol: {}", prof.protocol)),
    }
}
