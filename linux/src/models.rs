#![allow(dead_code)]
use serde::{Deserialize, Serialize};

pub const COMMUNITY_GROUP_ID: &str = "community";
pub const LOCAL_GROUP_ID: &str = "local";
pub const COMMUNITY_SUB_URL: &str = "https://junify.fun/subs";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum NavTab {
    Home,
    Profiles,
    Routing,
    Settings,
    Logs,
    About,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "kebab-case")]
pub enum ProxyMode {
    #[default]
    Proxy,
    Tun,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "kebab-case")]
pub enum PingMethod {
    #[default]
    ProxyGet,
    ProxyHead,
    Tcp,
    Icmp,
}

impl PingMethod {
    pub const ALL: [PingMethod; 4] = [
        PingMethod::ProxyGet,
        PingMethod::ProxyHead,
        PingMethod::Tcp,
        PingMethod::Icmp,
    ];

    pub fn label(&self, ru: bool) -> &'static str {
        match (self, ru) {
            (PingMethod::ProxyGet, true) => "Прокси GET",
            (PingMethod::ProxyGet, false) => "Proxy GET",
            (PingMethod::ProxyHead, true) => "Прокси HEAD",
            (PingMethod::ProxyHead, false) => "Proxy HEAD",
            (PingMethod::Tcp, _) => "TCP",
            (PingMethod::Icmp, _) => "ICMP",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum GroupKind {
    Subscription,
    Local,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ProfileGroup {
    pub id: String,
    pub name: String,
    pub kind: GroupKind,
    #[serde(default)]
    pub locked: bool,
    #[serde(default)]
    pub pinned: bool,
    #[serde(default)]
    pub url: Option<String>,
    #[serde(default)]
    pub domain: Option<String>,
    #[serde(default)]
    pub upload: Option<u64>,
    #[serde(default)]
    pub download: Option<u64>,
    #[serde(default)]
    pub total: Option<u64>,
    #[serde(default)]
    pub expire: Option<u64>,
    #[serde(default)]
    pub last_updated: Option<u64>,
    #[serde(default)]
    pub update_interval_hours: Option<u32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Profile {
    pub id: String,
    pub name: String,
    pub group: String,
    pub protocol: String,
    pub host: String,
    pub port: u16,
    pub security: String,
    pub transport: String,
    pub source: String,
    #[serde(default)]
    pub is_json: bool,
    #[serde(default)]
    pub pinned: bool,
    #[serde(default)]
    pub sub_order: usize,
    #[serde(default)]
    pub subscription: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Catalog {
    pub groups: Vec<ProfileGroup>,
    pub profiles: Vec<Profile>,
}

impl Default for Catalog {
    fn default() -> Self {
        Self {
            groups: vec![
                ProfileGroup {
                    id: COMMUNITY_GROUP_ID.into(),
                    name: "Community".into(),
                    kind: GroupKind::Subscription,
                    locked: true,
                    pinned: true,
                    url: Some(COMMUNITY_SUB_URL.into()),
                    domain: Some("junify.fun".into()),
                    upload: None,
                    download: None,
                    total: None,
                    expire: None,
                    last_updated: None,
                    update_interval_hours: None,
                },
                ProfileGroup {
                    id: LOCAL_GROUP_ID.into(),
                    name: "Одиночные конфиги".into(),
                    kind: GroupKind::Local,
                    locked: true,
                    pinned: false,
                    url: None,
                    domain: None,
                    upload: None,
                    download: None,
                    total: None,
                    expire: None,
                    last_updated: None,
                    update_interval_hours: None,
                },
            ],
            profiles: Vec::new(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ThemeColors {
    pub accent_button: [f32; 3],
    pub panel_bg: [f32; 3],
    pub nav_bg: [f32; 3],
    pub window_bg: [f32; 3],
    pub wallpaper_path: Option<String>,
    pub panel_opacity: f32,
}

impl Default for ThemeColors {
    fn default() -> Self {
        Self {
            accent_button: [0.24, 0.49, 0.96], // Material 3 primary blue
            panel_bg: [0.11, 0.13, 0.17],
            nav_bg: [0.08, 0.10, 0.13],
            window_bg: [0.06, 0.07, 0.10],
            wallpaper_path: None,
            panel_opacity: 0.92,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppSettings {
    pub active_profile: Option<String>,
    pub mode: ProxyMode,
    pub ping_method: PingMethod,
    pub http_port: u16,
    pub socks_port: u16,
    pub fingerprint: String,
    pub send_hwid: bool,
    pub routing_mode: String,
    pub routing_strategy: String,
    pub routing_local: bool,
    pub routing_rules: String,
    pub debug_logs: bool,
    pub lang_ru: bool,
    pub theme: ThemeColors,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            active_profile: None,
            mode: ProxyMode::Proxy,
            ping_method: PingMethod::ProxyGet,
            http_port: 10809,
            socks_port: 10808,
            fingerprint: "firefox".into(),
            send_hwid: true,
            routing_mode: "vpn".into(),
            routing_strategy: "IPIfNonMatch".into(),
            routing_local: true,
            routing_rules: String::new(),
            debug_logs: false,
            lang_ru: true,
            theme: ThemeColors::default(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct PingResult {
    pub status: PingStatus,
    pub ms: u32,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PingStatus {
    Waiting,
    Ok,
    Timeout,
    Unavailable,
    Error(String),
}

#[derive(Debug, Clone)]
pub struct LogEntry {
    pub time: String,
    pub component: String,
    pub level: LogLevel,
    pub message: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LogLevel {
    Info,
    Warn,
    Error,
    Debug,
}
