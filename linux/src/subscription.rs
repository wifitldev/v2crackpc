use reqwest::header::HeaderMap;
use url::Url;

use crate::models::{Catalog, GroupKind, ProfileGroup};
use crate::parser::{b64_decode_flex, parse_import_payload};

#[derive(Debug, Default)]
pub struct SubMeta {
    pub title: Option<String>,
    pub upload: Option<u64>,
    pub download: Option<u64>,
    pub total: Option<u64>,
    pub expire: Option<u64>,
    pub update_interval_hours: Option<u32>,
}

fn parse_headers(headers: &HeaderMap) -> SubMeta {
    let mut meta = SubMeta::default();

    if let Some(val) = headers.get("subscription-userinfo").and_then(|v| v.to_str().ok()) {
        for part in val.split(';') {
            if let Some((k, v)) = part.trim().split_once('=') {
                let n = v.trim().parse::<u64>().ok();
                match k.trim().to_lowercase().as_str() {
                    "upload" => meta.upload = n,
                    "download" => meta.download = n,
                    "total" => meta.total = n,
                    "expire" => meta.expire = n,
                    _ => {}
                }
            }
        }
    }

    if let Some(val) = headers.get("profile-title").and_then(|v| v.to_str().ok()) {
        let t = val.trim();
        let decoded = if let Some(b64) = t.strip_prefix("base64:").or_else(|| t.strip_prefix("BASE64:")) {
            b64_decode_flex(b64).unwrap_or_else(|| t.to_string())
        } else {
            t.to_string()
        };
        let clean = decoded.trim().chars().take(90).collect::<String>();
        if !clean.is_empty() {
            if let Some(val) = headers.get("profile-update-interval").and_then(|v| v.to_str().ok()) {
        if let Ok(hrs) = val.trim().parse::<u32>() {
            if (1..=720).contains(&hrs) {
                meta.update_interval_hours = Some(hrs);
            }
        }
    }

    meta.title = Some(clean);
        }
    }

    if let Some(val) = headers.get("profile-update-interval").and_then(|v| v.to_str().ok()) {
        if let Ok(hrs) = val.trim().parse::<u32>() {
            if (1..=720).contains(&hrs) {
                meta.update_interval_hours = Some(hrs);
            }
        }
    }

    meta
}

pub async fn fetch_subscription(url: &str, send_hwid: bool) -> Result<(String, SubMeta), String> {
    let client = reqwest::Client::builder()
        .http1_only()
        .timeout(std::time::Duration::from_secs(15))
        .user_agent("Happ/4.13.0")
        .build()
        .map_err(|e| e.to_string())?;

    let mut req = client.get(url);
    if send_hwid {
        req = req
            .header("x-hwid", "8f42b9a1c3d7e056")
            .header("x-device-os", "Android")
            .header("x-ver-os", "13")
            .header("x-device-model", "KG5n");
    }

    let resp = req
        .send()
        .await
        .map_err(|_| "Failed to fetch subscription over HTTPS.".to_string())?;

    if !resp.status().is_success() {
        return Err(format!("Subscription HTTP error: {}", resp.status().as_u16()));
    }

    let meta = parse_headers(resp.headers());
    let body = resp
        .text()
        .await
        .map_err(|_| "Failed to read subscription body.".to_string())?;

    Ok((body, meta))
}

pub struct MergeStats {
    pub group_id: String,
    pub added: usize,
    pub existing: usize,
    pub skipped: usize,
}

pub fn merge_subscription(
    cat: &mut Catalog,
    url: &str,
    custom_name: Option<String>,
    body: &str,
    meta: SubMeta,
    existing_group_id: Option<&str>,
) -> MergeStats {
    let now = chrono::Utc::now().timestamp() as u64;
    let domain = Url::parse(url)
        .ok()
        .and_then(|u| u.host_str().map(|s| s.to_string()));

    let group_id = if let Some(gid) = existing_group_id {
        gid.to_string()
    } else if let Some(g) = cat.groups.iter().find(|g| g.url.as_deref() == Some(url)) {
        g.id.clone()
    } else {
        let gid = format!("sub-{}", &uuid::Uuid::new_v4().to_string()[..8]);
        let name = custom_name
            .filter(|s| !s.trim().is_empty())
            .or_else(|| meta.title.clone())
            .or_else(|| domain.clone())
            .unwrap_or_else(|| "Subscription".into());
        cat.groups.push(ProfileGroup {
            id: gid.clone(),
            name,
            kind: GroupKind::Subscription,
            locked: false,
            pinned: false,
            url: Some(url.to_string()),
            domain: domain.clone(),
            upload: meta.upload,
            download: meta.download,
            total: meta.total,
            expire: meta.expire,
            last_updated: Some(now),
            update_interval_hours: meta.update_interval_hours,
        });
        gid
    };

    if let Some(g) = cat.groups.iter_mut().find(|g| g.id == group_id) {
        if !g.locked {
            if let Some(t) = meta.title {
                if g.name == g.domain.clone().unwrap_or_default() || g.name == "Subscription" {
                    g.name = t;
                }
            }
        }
        if meta.upload.is_some() {
            g.upload = meta.upload;
        }
        if meta.download.is_some() {
            g.download = meta.download;
        }
        if meta.total.is_some() {
            g.total = meta.total;
        }
        if meta.expire.is_some() {
            g.expire = meta.expire;
        }
        if meta.update_interval_hours.is_some() {
            g.update_interval_hours = meta.update_interval_hours;
        }
        g.last_updated = Some(now);
    }

    let (parsed, skipped) = parse_import_payload(body, &group_id, Some(group_id.clone()));

    // Preserve ID and pinned state for matching sources, preserve subscription order
    let mut old_by_src = std::collections::HashMap::new();
    for p in cat.profiles.iter().filter(|p| p.group == group_id) {
        old_by_src.insert(p.source.clone(), (p.id.clone(), p.pinned));
    }

    cat.profiles.retain(|p| p.group != group_id);

    let mut added = 0;
    let mut existing = 0;
    for (idx, mut p) in parsed.into_iter().enumerate() {
        p.sub_order = idx;
        if let Some((old_id, old_pin)) = old_by_src.remove(&p.source) {
            p.id = old_id;
            p.pinned = old_pin;
            existing += 1;
        } else {
            added += 1;
        }
        cat.profiles.push(p);
    }

    MergeStats {
        group_id,
        added,
        existing,
        skipped,
    }
}
