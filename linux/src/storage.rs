use std::fs;
use std::path::PathBuf;

use crate::models::{AppSettings, Catalog, COMMUNITY_GROUP_ID, LOCAL_GROUP_ID};

pub fn config_dir() -> PathBuf {
    let base = dirs::config_dir().unwrap_or_else(|| PathBuf::from("."));
    let dir = base.join("v2crack");
    let _ = fs::create_dir_all(&dir);
    dir
}

pub fn runtime_config_path() -> PathBuf {
    config_dir().join("runtime.json")
}

pub fn load_catalog() -> Catalog {
    let path = config_dir().join("profiles.json");
    let mut cat: Catalog = fs::read_to_string(&path)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default();

    // Always protect built-in Community and Single Configs groups
    let def = Catalog::default();
    if let Some(comm) = cat.groups.iter_mut().find(|g| g.id == COMMUNITY_GROUP_ID) {
        comm.url = Some(crate::models::COMMUNITY_SUB_URL.into());
        comm.domain = Some("junify.fun".into());
        comm.locked = true;
    } else {
        cat.groups.insert(0, def.groups[0].clone());
    }
    if !cat.groups.iter().any(|g| g.id == LOCAL_GROUP_ID) {
        cat.groups.push(def.groups[1].clone());
    }
    cat
}

pub fn save_catalog(cat: &Catalog) -> Result<(), String> {
    let path = config_dir().join("profiles.json");
    let data = serde_json::to_string_pretty(cat).map_err(|e| e.to_string())?;
    fs::write(&path, data).map_err(|e| e.to_string())
}

pub fn load_settings() -> AppSettings {
    let path = config_dir().join("settings.json");
    fs::read_to_string(&path)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

pub fn save_settings(settings: &AppSettings) -> Result<(), String> {
    let path = config_dir().join("settings.json");
    let data = serde_json::to_string_pretty(settings).map_err(|e| e.to_string())?;
    fs::write(&path, data).map_err(|e| e.to_string())
}
