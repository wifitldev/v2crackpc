mod models;
mod parser;
mod ping;
mod storage;
mod subscription;
mod system_proxy;
mod xray;

use std::process::{Child, Command};
use std::sync::{Arc, Mutex};

use serde_json::{json, Value};
use tao::dpi::LogicalSize;
use tao::event::{Event, WindowEvent};
use tao::event_loop::{ControlFlow, EventLoopBuilder, EventLoopProxy};
use tao::platform::unix::WindowExtUnix;
use tao::window::{Icon as WindowIcon, WindowBuilder};
use wry::http::Response;
use wry::{WebViewBuilder, WebViewBuilderExtUnix};

use models::{
    AppSettings, Catalog, GroupKind, PingMethod, PingStatus, Profile, ProfileGroup, ProxyMode,
    LOCAL_GROUP_ID,
};

const APP_VERSION: &str = "1.0.0";

fn compare_semver(a: &str, b: &str) -> std::cmp::Ordering {
    fn split(s: &str) -> (&str, Option<&str>) {
        let trimmed = s.trim().trim_start_matches(['v', 'V']);
        match trimmed.split_once('-') {
            Some((core, pre)) => (core, Some(pre)),
            None => (trimmed, None),
        }
    }
    let (ca, pa) = split(a);
    let (cb, pb) = split(b);
    let va: Vec<u64> = ca.split('.').map(|x| x.parse().unwrap_or(0)).collect();
    let vb: Vec<u64> = cb.split('.').map(|x| x.parse().unwrap_or(0)).collect();
    let max = va.len().max(vb.len());
    for i in 0..max {
        let na = *va.get(i).unwrap_or(&0);
        let nb = *vb.get(i).unwrap_or(&0);
        if na != nb {
            return na.cmp(&nb);
        }
    }
    match (pa, pb) {
        (None, None) => std::cmp::Ordering::Equal,
        (None, Some(_)) => std::cmp::Ordering::Greater,
        (Some(_), None) => std::cmp::Ordering::Less,
        (Some(sa), Some(sb)) => {
            let p1: Vec<&str> = sa.split('.').collect();
            let p2: Vec<&str> = sb.split('.').collect();
            let pmax = p1.len().max(p2.len());
            for i in 0..pmax {
                match (p1.get(i), p2.get(i)) {
                    (None, Some(_)) => return std::cmp::Ordering::Less,
                    (Some(_), None) => return std::cmp::Ordering::Greater,
                    (Some(x), Some(y)) => {
                        let ord = match (x.parse::<u64>(), y.parse::<u64>()) {
                            (Ok(nx), Ok(ny)) => nx.cmp(&ny),
                            _ => x.to_ascii_lowercase().cmp(&y.to_ascii_lowercase()),
                        };
                        if ord != std::cmp::Ordering::Equal {
                            return ord;
                        }
                    }
                    (None, None) => {}
                }
            }
            std::cmp::Ordering::Equal
        }
    }
}
const INDEX_HTML: &[u8] = include_bytes!("../ui/index.html");
const LUCIDE_JS: &[u8] = include_bytes!("../ui/lucide.min.js");
const QR_JS: &[u8] = include_bytes!("../ui/qr.js");
const ICON_RGBA: &[u8] = include_bytes!("../ui/icon_64.rgba");
const ICON_ARGB: &[u8] = include_bytes!("../ui/icon_64.argb");

const BRIDGE_INIT_SCRIPT: &str = r#"
(function() {
  window.chrome = window.chrome || {};
  const listeners = [];
  window.chrome.webview = {
    postMessage: function(msg) {
      try { window.ipc.postMessage(JSON.stringify(msg)); } catch (e) { console.error(e); }
    },
    addEventListener: function(type, fn) {
      if (type === 'message' && typeof fn === 'function') listeners.push(fn);
    },
    removeEventListener: function(type, fn) {
      const i = listeners.indexOf(fn);
      if (i >= 0) listeners.splice(i, 1);
    }
  };
  window.__v2cDispatch = function(data) {
    for (const fn of listeners.slice()) {
      try { fn({ data }); } catch (e) { console.error(e); }
    }
  };
})();
"#;

#[derive(Debug)]
enum UserEvent {
    SendToUi(Value),
    IpcFromUi(String),
    ShowWindow,
    TrayToggleConnect,
    QuitApp,
}

struct V2CrackTray {
    proxy: EventLoopProxy<UserEvent>,
    connected: bool,
}

impl ksni::Tray for V2CrackTray {
    fn id(&self) -> String {
        "v2crack-linux".into()
    }
    fn title(&self) -> String {
        if self.connected {
            "v2crackPC Linux (Online)".into()
        } else {
            "v2crackPC Linux".into()
        }
    }
    fn icon_pixmap(&self) -> Vec<ksni::Icon> {
        vec![ksni::Icon {
            width: 64,
            height: 64,
            data: ICON_ARGB.to_vec(),
        }]
    }
    fn activate(&mut self, _x: i32, _y: i32) {
        let _ = self.proxy.send_event(UserEvent::ShowWindow);
    }
    fn menu(&self) -> Vec<ksni::MenuItem<Self>> {
        use ksni::menu::*;
        vec![
            StandardItem {
                label: "Открыть v2crackPC".into(),
                activate: Box::new(|this: &mut Self| {
                    let _ = this.proxy.send_event(UserEvent::ShowWindow);
                }),
                ..Default::default()
            }
            .into(),
            StandardItem {
                label: if self.connected {
                    "Отключить".into()
                } else {
                    "Подключить".into()
                },
                activate: Box::new(|this: &mut Self| {
                    let _ = this.proxy.send_event(UserEvent::TrayToggleConnect);
                }),
                ..Default::default()
            }
            .into(),
            MenuItem::Separator,
            StandardItem {
                label: "Выйти".into(),
                activate: Box::new(|this: &mut Self| {
                    let _ = this.proxy.send_event(UserEvent::QuitApp);
                }),
                ..Default::default()
            }
            .into(),
        ]
    }
}

struct AppState {
    catalog: Catalog,
    settings: AppSettings,
    xray_child: Option<Child>,
    connected: bool,
    importing: bool,
}

fn group_to_ui(g: &ProfileGroup) -> Value {
    let last_utc = g.last_updated.map(|ts| {
        chrono::DateTime::from_timestamp(ts as i64, 0)
            .map(|dt| dt.to_rfc3339())
            .unwrap_or_default()
    });
    json!({
        "Id": g.id,
        "Name": g.name,
        "Kind": match g.kind { GroupKind::Subscription => "subscription", GroupKind::Local => "local" },
        "Locked": g.locked,
        "Pinned": g.pinned,
        "Domain": g.domain.clone().unwrap_or_default(),
        "Upload": g.upload,
        "Download": g.download,
        "Total": g.total,
        "Expire": g.expire,
        "LastUpdatedUtc": last_utc,
        "UpdateIntervalHours": g.update_interval_hours.unwrap_or(24)
    })
}

fn profile_to_ui(p: &Profile) -> Value {
    let proto = if p.protocol == "shadowsocks" {
        "ss"
    } else {
        p.protocol.as_str()
    };
    json!({
        "Id": p.id,
        "Name": p.name,
        "Group": p.group,
        "Protocol": proto,
        "Security": p.security,
        "Transport": p.transport,
        "Pinned": p.pinned,
        "CanDelete": p.subscription.is_none(),
        "CanPing": true,
        "CanProxyPing": true,
        "Order": p.sub_order
    })
}

fn catalog_payload(cat: &Catalog, msg_type: &str) -> Value {
    let groups: Vec<Value> = cat.groups.iter().map(group_to_ui).collect();
    let profiles: Vec<Value> = cat.profiles.iter().map(profile_to_ui).collect();
    json!({
        "type": msg_type,
        "groups": groups,
        "profiles": profiles
    })
}

fn parse_ping_method(s: &str) -> PingMethod {
    match s {
        "icmp" => PingMethod::Icmp,
        "tcp" => PingMethod::Tcp,
        "proxy-head" => PingMethod::ProxyHead,
        _ => PingMethod::ProxyGet,
    }
}

fn ping_method_str(m: PingMethod) -> &'static str {
    match m {
        PingMethod::Icmp => "icmp",
        PingMethod::Tcp => "tcp",
        PingMethod::ProxyGet => "proxy-get",
        PingMethod::ProxyHead => "proxy-head",
    }
}

fn send_ui(proxy: &EventLoopProxy<UserEvent>, val: Value) {
    let _ = proxy.send_event(UserEvent::SendToUi(val));
}

fn autostart_path() -> std::path::PathBuf {
    dirs::config_dir()
        .unwrap_or_else(|| std::path::PathBuf::from("."))
        .join("autostart")
        .join("v2crack.desktop")
}

fn read_linux_clipboard() -> String {
    for (cmd, args) in [
        ("wl-paste", &["-n"][..]),
        ("xclip", &["-o", "-selection", "clipboard"][..]),
        ("xsel", &["-ob"][..]),
    ] {
        if let Ok(out) = Command::new(cmd).args(args).output() {
            if out.status.success() {
                return String::from_utf8_lossy(&out.stdout).to_string();
            }
        }
    }
    String::new()
}

fn write_linux_clipboard(text: &str) {
    use std::io::Write;
    for (cmd, args) in [
        ("wl-copy", &[][..]),
        ("xclip", &["-selection", "clipboard"][..]),
        ("xsel", &["-ib"][..]),
    ] {
        if let Ok(mut child) = Command::new(cmd)
            .args(args)
            .stdin(std::process::Stdio::piped())
            .spawn()
        {
            if let Some(mut stdin) = child.stdin.take() {
                let _ = stdin.write_all(text.as_bytes());
            }
            let _ = child.wait();
            return;
        }
    }
}

fn apply_ui_settings(st: &mut AppSettings, msg: &Value) {
    if let Some(m) = msg.get("mode").and_then(|v| v.as_str()) {
        st.mode = if m == "tun" { ProxyMode::Tun } else { ProxyMode::Proxy };
    }
    if let Some(p) = msg.get("proxyPort").and_then(|v| v.as_u64()) {
        if (1024..=65535).contains(&p) {
            st.http_port = p as u16;
        }
    }
    if let Some(pm) = msg.get("pingMethod").and_then(|v| v.as_str()) {
        st.ping_method = parse_ping_method(pm);
    }
    if let Some(fp) = msg.get("fingerprint").and_then(|v| v.as_str()) {
        if !fp.is_empty() {
            st.fingerprint = fp.to_string();
        }
    }
    if let Some(dbg) = msg.get("debug").and_then(|v| v.as_bool()) {
        st.debug_logs = dbg;
    }
    if let Some(r) = msg.get("routing").and_then(|v| v.as_object()) {
        if let Some(rm) = r.get("mode").and_then(|v| v.as_str()) {
            st.routing_mode = rm.to_string();
        }
        if let Some(rs) = r.get("strategy").and_then(|v| v.as_str()) {
            st.routing_strategy = rs.to_string();
        }
        if let Some(loc) = r.get("local").and_then(|v| v.as_bool()) {
            st.routing_local = loc;
        }
        if let Some(rules) = r.get("rules").and_then(|v| v.as_str()) {
            st.routing_rules = rules.to_string();
        }
    }
    let _ = storage::save_settings(st);
}

fn read_net_bytes(prefer_tun: bool) -> (u64, u64) {
    let content = match std::fs::read_to_string("/proc/net/dev") {
        Ok(c) => c,
        Err(_) => return (0, 0),
    };
    if prefer_tun {
        for line in content.lines().skip(2) {
            if let Some((iface, rest)) = line.split_once(':') {
                if iface.trim() == "v2crack0" {
                    let cols: Vec<u64> = rest
                        .split_whitespace()
                        .filter_map(|s| s.parse().ok())
                        .collect();
                    if cols.len() >= 9 {
                        // On TUN, host TX goes into tunnel, host RX comes from tunnel
                        return (cols[0], cols[8]);
                    }
                }
            }
        }
    }
    let mut rx = 0u64;
    let mut tx = 0u64;
    for line in content.lines().skip(2) {
        if let Some((iface, rest)) = line.split_once(':') {
            let name = iface.trim();
            if name == "lo" || name == "v2crack0" || name.starts_with("docker") || name.starts_with("br-") {
                continue;
            }
            let cols: Vec<u64> = rest
                .split_whitespace()
                .filter_map(|s| s.parse().ok())
                .collect();
            if cols.len() >= 9 {
                rx = rx.saturating_add(cols[0]);
                tx = tx.saturating_add(cols[8]);
            }
        }
    }
    (rx, tx)
}

fn stop_vpn_locked(app: &mut AppState) {
    let was_tun = (app.connected && app.settings.mode == ProxyMode::Tun) || xray::has_orphan_tun();
    if was_tun {
        xray::stop_tun_helper();
    }
    if let Some(mut child) = app.xray_child.take() {
        let _ = child.kill();
        let _ = child.wait();
    }
    if app.connected {
        if app.settings.mode == ProxyMode::Proxy {
            system_proxy::disable_system_proxy();
        }
        app.connected = false;
    }
}

fn handle_ipc(
    raw: String,
    state: Arc<Mutex<AppState>>,
    rt: Arc<tokio::runtime::Runtime>,
    proxy: EventLoopProxy<UserEvent>,
) {
    let msg: Value = match serde_json::from_str(&raw) {
        Ok(v) => v,
        Err(_) => return,
    };
    let action = msg.get("action").and_then(|v| v.as_str()).unwrap_or("");
    let input = msg.get("input").and_then(|v| v.as_str()).unwrap_or("").to_string();
    let prof_id = msg.get("profile").and_then(|v| v.as_str()).unwrap_or("").to_string();
    let group_id = msg.get("group").and_then(|v| v.as_str()).unwrap_or("").to_string();
    let name_arg = msg.get("name").and_then(|v| v.as_str()).unwrap_or("").to_string();

    {
        let mut app = state.lock().unwrap();
        apply_ui_settings(&mut app.settings, &msg);
    }

    match action {
        "listProfiles" | "inspect" => {
            let app = state.lock().unwrap();
            // On Linux, TUN elevates only xray via pkexec, so UI never needs root relaunch
            send_ui(
                &proxy,
                json!({
                    "type": "hostInfo",
                    "isAdmin": true,
                    "autostart": autostart_path().is_file(),
                    "version": APP_VERSION,
                    "os": "Linux"
                }),
            );
            send_ui(&proxy, catalog_payload(&app.catalog, "profiles"));
            send_ui(
                &proxy,
                json!({
                    "type": "status",
                    "state": if app.connected { "online" } else { "offline" },
                    "error": ""
                }),
            );
        }

        "connect" => {
            let state_c = state.clone();
            let proxy_c = proxy.clone();
            let prof_id_c = prof_id.clone();
            rt.spawn_blocking(move || {
                let (prof, settings) = {
                    let mut app = state_c.lock().unwrap();
                    stop_vpn_locked(&mut app);
                    if !prof_id_c.is_empty() {
                        app.settings.active_profile = Some(prof_id_c.clone());
                        let _ = storage::save_settings(&app.settings);
                    }
                    let target_id = app.settings.active_profile.clone().unwrap_or_default();
                    let p = app.catalog.profiles.iter().find(|p| p.id == target_id).cloned();
                    (p, app.settings.clone())
                };
                let prof = match prof {
                    Some(p) => p,
                    None => {
                        send_ui(
                            &proxy_c,
                            json!({ "type": "status", "state": "offline", "error": "Сначала выбери сервер в разделе «Профили»." }),
                        );
                        return;
                    }
                };
                let cfg = match xray::build_runtime_config(&prof, &settings) {
                    Ok(c) => c,
                    Err(e) => {
                        send_ui(&proxy_c, json!({ "type": "status", "state": "offline", "error": e }));
                        return;
                    }
                };
                let cfg_path = storage::runtime_config_path();
                if let Err(e) = std::fs::write(&cfg_path, serde_json::to_string_pretty(&cfg).unwrap_or_default()) {
                    send_ui(&proxy_c, json!({ "type": "status", "state": "offline", "error": e.to_string() }));
                    return;
                }
                let is_tun = settings.mode == ProxyMode::Tun;
                match xray::spawn_xray(&cfg_path, is_tun) {
                    Ok(mut child) => {
                        // Wait until local HTTP port actually opens (up to 4s for Proxy, 25s for TUN pkexec password)
                        let max_wait = if is_tun { 250 } else { 40 };
                        let mut port_ready = false;
                        let mut exited_early = false;
                        for _ in 0..max_wait {
                            if std::net::TcpStream::connect(("127.0.0.1", settings.http_port)).is_ok() {
                                port_ready = true;
                                break;
                            }
                            if let Ok(Some(_)) = child.try_wait() {
                                exited_early = true;
                                break;
                            }
                            std::thread::sleep(std::time::Duration::from_millis(100));
                        }
                        if !port_ready {
                            let _ = child.kill();
                            let _ = child.wait();
                            let err_tail = std::fs::read_to_string("/tmp/v2crack-xray.log")
                                .ok()
                                .and_then(|s| s.lines().rev().find(|l| !l.trim().is_empty()).map(|l| l.trim().to_string()))
                                .unwrap_or_default();
                            let msg = if exited_early {
                                if err_tail.is_empty() {
                                    if is_tun { "Отменено или не удалось запустить TUN (pkexec).".into() }
                                    else { "Ядро Xray завершилось при запуске.".into() }
                                } else {
                                    format!("Xray завершился: {}", err_tail)
                                }
                            } else {
                                format!("Xray не открыл порт 127.0.0.1:{}. {}", settings.http_port, err_tail)
                            };
                            send_ui(&proxy_c, json!({ "type": "log", "message": msg.clone() }));
                            send_ui(&proxy_c, json!({ "type": "status", "state": "offline", "error": msg }));
                            return;
                        }
                        {
                            let mut app = state_c.lock().unwrap();
                            app.xray_child = Some(child);
                            app.connected = true;
                        }
                        let socks_port = if settings.socks_port == settings.http_port {
                            settings.http_port.saturating_add(1)
                        } else {
                            settings.socks_port
                        };
                        if !is_tun {
                            let note = system_proxy::enable_system_proxy(
                                settings.http_port,
                                socks_port,
                            );
                            send_ui(&proxy_c, json!({ "type": "log", "message": note }));
                        } else {
                            send_ui(&proxy_c, json!({ "type": "log", "message": "TUN started via pkexec (v2crack0)." }));
                        }
                        send_ui(&proxy_c, json!({ "type": "status", "state": "online", "error": "" }));
                    }
                    Err(e) => {
                        send_ui(&proxy_c, json!({ "type": "log", "message": e.clone() }));
                        send_ui(&proxy_c, json!({ "type": "status", "state": "offline", "error": e }));
                    }
                }
            });
        }

        "disconnect" => {
            let state_c = state.clone();
            let proxy_c = proxy.clone();
            rt.spawn_blocking(move || {
                let mut app = state_c.lock().unwrap();
                stop_vpn_locked(&mut app);
                send_ui(&proxy_c, json!({ "type": "status", "state": "offline", "error": "" }));
            });
        }

        "import" => {
            let trimmed = input.trim().to_string();
            if trimmed.is_empty() {
                send_ui(&proxy, json!({ "type": "importError", "error": "Пустой ввод." }));
                return;
            }
            if trimmed.starts_with("https://") || trimmed.starts_with("http://") {
                let send_hwid = {
                    let mut app = state.lock().unwrap();
                    if app.importing {
                        send_ui(&proxy, json!({ "type": "importError", "busy": true, "error": "Импорт уже выполняется." }));
                        return;
                    }
                    app.importing = true;
                    app.settings.send_hwid
                };
                send_ui(&proxy, json!({ "type": "log", "message": "Subscription download started." }));
                let state_c = state.clone();
                let proxy_c = proxy.clone();
                let custom_name = if name_arg.trim().is_empty() { None } else { Some(name_arg) };
                rt.spawn(async move {
                    let res = subscription::fetch_subscription(&trimmed, send_hwid).await;
                    let mut app = state_c.lock().unwrap();
                    app.importing = false;
                    match res {
                        Ok((body, meta)) => {
                            let stats = subscription::merge_subscription(
                                &mut app.catalog,
                                &trimmed,
                                custom_name,
                                &body,
                                meta,
                                None,
                            );
                            let _ = storage::save_catalog(&app.catalog);
                            let mut payload = catalog_payload(&app.catalog, "imported");
                            payload["group"] = json!(stats.group_id);
                            payload["select"] = json!(true);
                            payload["Added"] = json!(stats.added);
                            payload["Duplicate"] = json!(stats.existing);
                            payload["Skipped"] = json!(stats.skipped);
                            send_ui(
                                &proxy_c,
                                json!({ "type": "log", "message": format!("Import finished: added={}, existing={}, skipped={}.", stats.added, stats.existing, stats.skipped) }),
                            );
                            send_ui(&proxy_c, payload);
                        }
                        Err(e) => {
                            send_ui(&proxy_c, json!({ "type": "log", "message": format!("Subscription import error: {}", e) }));
                            send_ui(&proxy_c, json!({ "type": "importError", "error": e }));
                        }
                    }
                });
            } else {
                let mut app = state.lock().unwrap();
                let (parsed, skipped) = parser::parse_import_payload(&trimmed, LOCAL_GROUP_ID, None);
                if parsed.is_empty() {
                    send_ui(
                        &proxy,
                        json!({ "type": "importError", "error": "Поддерживаемых профилей не найдено. Проверь формат ссылки или JSON." }),
                    );
                    return;
                }
                let mut added = 0;
                let mut dup = 0;
                for p in parsed {
                    if app.catalog.profiles.iter().any(|e| e.source == p.source) {
                        dup += 1;
                    } else {
                        app.catalog.profiles.push(p);
                        added += 1;
                    }
                }
                let _ = storage::save_catalog(&app.catalog);
                let mut payload = catalog_payload(&app.catalog, "imported");
                payload["group"] = json!(LOCAL_GROUP_ID);
                payload["select"] = json!(true);
                payload["Added"] = json!(added);
                payload["Duplicate"] = json!(dup);
                payload["Skipped"] = json!(skipped);
                send_ui(&proxy, payload);
            }
        }

        "refreshGroup" => {
            let (url, send_hwid) = {
                let mut app = state.lock().unwrap();
                if app.importing {
                    send_ui(&proxy, json!({ "type": "importError", "busy": true, "error": "Обновление уже выполняется." }));
                    return;
                }
                let u = match app.catalog.groups.iter().find(|g| g.id == group_id).and_then(|g| g.url.clone()) {
                    Some(u) => u,
                    None => {
                        send_ui(&proxy, json!({ "type": "importError", "error": "У этой группы нет URL подписки." }));
                        return;
                    }
                };
                app.importing = true;
                (u, app.settings.send_hwid)
            };
            let state_c = state.clone();
            let proxy_c = proxy.clone();
            let gid_c = group_id.clone();
            send_ui(&proxy, json!({ "type": "log", "message": "Subscription refresh started." }));
            rt.spawn(async move {
                let res = subscription::fetch_subscription(&url, send_hwid).await;
                let mut app = state_c.lock().unwrap();
                app.importing = false;
                match res {
                    Ok((body, meta)) => {
                        let stats = subscription::merge_subscription(
                            &mut app.catalog,
                            &url,
                            None,
                            &body,
                            meta,
                            Some(&gid_c),
                        );
                        let _ = storage::save_catalog(&app.catalog);
                        let mut payload = catalog_payload(&app.catalog, "imported");
                        payload["group"] = json!(stats.group_id);
                        payload["select"] = json!(false);
                        payload["Added"] = json!(stats.added);
                        payload["Duplicate"] = json!(stats.existing);
                        payload["Skipped"] = json!(stats.skipped);
                        send_ui(
                            &proxy_c,
                            json!({ "type": "log", "message": format!("Subscription refreshed: added={}, existing={}, skipped={}.", stats.added, stats.existing, stats.skipped) }),
                        );
                        send_ui(&proxy_c, payload);
                    }
                    Err(e) => {
                        send_ui(&proxy_c, json!({ "type": "log", "message": format!("Subscription refresh failed: {}", e) }));
                        send_ui(&proxy_c, json!({ "type": "importError", "error": e }));
                    }
                }
            });
        }

        "pinProfile" | "renameProfile" | "deleteProfile" | "moveProfile" | "renameGroup" | "pinGroup" | "deleteGroup" => {
            let mut app = state.lock().unwrap();
            let mut url_changed = false;
            match action {
                "pinProfile" => {
                    if let Some(p) = app.catalog.profiles.iter_mut().find(|p| p.id == prof_id) {
                        p.pinned = !p.pinned;
                    }
                }
                "renameProfile" => {
                    let clean = name_arg.trim();
                    if !clean.is_empty() {
                        if let Some(p) = app.catalog.profiles.iter_mut().find(|p| p.id == prof_id) {
                            p.name = clean.to_string();
                        }
                    }
                }
                "deleteProfile" => {
                    app.catalog.profiles.retain(|p| !(p.id == prof_id && p.subscription.is_none()));
                }
                "moveProfile" => {
                    if let Some(p) = app.catalog.profiles.iter_mut().find(|p| p.id == prof_id) {
                        if !group_id.is_empty() {
                            p.group = group_id.clone();
                        }
                    }
                }
                "renameGroup" => {
                    let clean = name_arg.trim();
                    let next_url = input.trim();
                    if !clean.is_empty() {
                        if let Some(g) = app.catalog.groups.iter_mut().find(|g| g.id == group_id && !g.locked) {
                            g.name = clean.to_string();
                            if !next_url.is_empty() && next_url.starts_with("https://") && g.url.is_some() {
                                let old_url = g.url.clone();
                                g.url = Some(next_url.to_string());
                                if let Ok(parsed) = reqwest::Url::parse(next_url) {
                                    g.domain = parsed.host_str().map(|s| s.to_string());
                                }
                                for p in &mut app.catalog.profiles {
                                    if p.group == group_id || (old_url.is_some() && p.subscription == old_url) {
                                        p.subscription = Some(next_url.to_string());
                                        p.group = group_id.clone();
                                    }
                                }
                                url_changed = true;
                            }
                        }
                    }
                }
                "pinGroup" => {
                    if let Some(g) = app.catalog.groups.iter_mut().find(|g| g.id == group_id && !g.locked) {
                        g.pinned = !g.pinned;
                    }
                }
                "deleteGroup" => {
                    if app.catalog.groups.iter().any(|g| g.id == group_id && !g.locked) {
                        for p in &mut app.catalog.profiles {
                            if p.group == group_id {
                                p.group = LOCAL_GROUP_ID.into();
                                p.subscription = None;
                            }
                        }
                        app.catalog.groups.retain(|g| g.id != group_id);
                    }
                }
                _ => {}
            }
            let _ = storage::save_catalog(&app.catalog);
            let mut payload = catalog_payload(&app.catalog, "groupChanged");
            payload["action"] = json!(action);
            payload["urlChanged"] = json!(url_changed);
            payload["group"] = json!(if action == "deleteGroup" { LOCAL_GROUP_ID } else { group_id.as_str() });
            send_ui(&proxy, payload);
        }

        "pingProfile" => {
            let (prof_opt, method, fp) = {
                let app = state.lock().unwrap();
                let p = app.catalog.profiles.iter().find(|p| p.id == prof_id).cloned();
                (p, app.settings.ping_method, app.settings.fingerprint.clone())
            };
            if let Some(prof) = prof_opt {
                let proxy_c = proxy.clone();
                rt.spawn(async move {
                    let r = ping::ping_profile(prof.clone(), method, fp.clone()).await;
                    let status_str = match r.status {
                        PingStatus::Ok => "ok",
                        PingStatus::Timeout => "timeout",
                        PingStatus::Unavailable => "unavailable",
                        PingStatus::Waiting => "waiting",
                        PingStatus::Error(_) => "failed",
                    };
                    send_ui(
                        &proxy_c,
                        json!({
                            "type": "ping",
                            "result": {
                                "Id": prof.id,
                                "Status": status_str,
                                "Milliseconds": r.ms,
                                "Method": ping_method_str(method),
                                "Core": "Xray",
                                "Fingerprint": fp
                            }
                        }),
                    );
                });
            }
        }

        "pingGroup" => {
            let (targets, method, fp) = {
                let app = state.lock().unwrap();
                let filter_ids: Vec<String> = input
                    .split(|c| c == ',' || c == '\n')
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty())
                    .collect();
                let list: Vec<Profile> = app
                    .catalog
                    .profiles
                    .iter()
                    .filter(|p| {
                        if !filter_ids.is_empty() {
                            filter_ids.contains(&p.id)
                        } else {
                            p.group == group_id
                        }
                    })
                    .cloned()
                    .collect();
                (list, app.settings.ping_method, app.settings.fingerprint.clone())
            };
            let proxy_c = proxy.clone();
            let gid_c = group_id.clone();
            rt.spawn(async move {
                let conc = match method {
                    PingMethod::ProxyGet | PingMethod::ProxyHead => 4,
                    _ => 8,
                };
                let sem = Arc::new(tokio::sync::Semaphore::new(conc));
                let mut handles = Vec::new();
                for prof in targets {
                    let permit = sem.clone().acquire_owned().await.unwrap();
                    let p_c = proxy_c.clone();
                    let fp_c = fp.clone();
                    handles.push(tokio::spawn(async move {
                        let _p = permit;
                        let r = ping::ping_profile(prof.clone(), method, fp_c.clone()).await;
                        let status_str = match r.status {
                            PingStatus::Ok => "ok",
                            PingStatus::Timeout => "timeout",
                            PingStatus::Unavailable => "unavailable",
                            PingStatus::Waiting => "waiting",
                            PingStatus::Error(_) => "failed",
                        };
                        send_ui(
                            &p_c,
                            json!({
                                "type": "ping",
                                "result": {
                                    "Id": prof.id,
                                    "Status": status_str,
                                    "Milliseconds": r.ms,
                                    "Method": ping_method_str(method),
                                    "Core": "Xray",
                                    "Fingerprint": fp_c
                                }
                            }),
                        );
                    }));
                }
                for h in handles {
                    let _ = h.await;
                }
                send_ui(
                    &proxy_c,
                    json!({
                        "type": "pingComplete",
                        "group": gid_c,
                        "method": ping_method_str(method),
                        "core": "Xray",
                        "fingerprint": fp
                    }),
                );
            });
        }

        "checkIp" => {
            let port_opt = {
                let app = state.lock().unwrap();
                if app.connected {
                    Some(app.settings.http_port)
                } else {
                    None
                }
            };
            let proxy_c = proxy.clone();
            rt.spawn(async move {
                match xray::check_external_ip(port_opt).await {
                    Ok((ip, cc)) => send_ui(&proxy_c, json!({ "type": "ipResult", "ip": ip, "country": cc })),
                    Err(e) => send_ui(&proxy_c, json!({ "type": "ipResult", "error": e })),
                }
            });
        }

        "listProcesses" => {
            let mut set = std::collections::BTreeSet::new();
            if let Ok(entries) = std::fs::read_dir("/proc") {
                for entry in entries.flatten() {
                    let fname = entry.file_name();
                    let s = fname.to_string_lossy();
                    if !s.chars().all(|c| c.is_ascii_digit()) {
                        continue;
                    }
                    if let Ok(comm) = std::fs::read_to_string(entry.path().join("comm")) {
                        let name = comm.trim().to_string();
                        if name.is_empty()
                            || name.starts_with("kworker")
                            || name.starts_with("ksoftirqd")
                            || name.starts_with("migration")
                            || name.starts_with("rcu_")
                            || name.starts_with("watchdog")
                            || name.starts_with("cpuhp")
                            || name.starts_with("irq/")
                            || name.starts_with("gsd-")
                            || name.starts_with("gvfs")
                            || name.starts_with("at-spi")
                            || matches!(name.as_str(), "systemd" | "dbus-daemon" | "kthreadd" | "init" | "bash" | "sh")
                        {
                            continue;
                        }
                        set.insert(name);
                    }
                }
            }
            let list: Vec<String> = set.into_iter().collect();
            send_ui(&proxy, json!({ "type": "processList", "processes": list }));
        }

        "inspectConfig" => {
            let app = state.lock().unwrap();
            let target_id = if !prof_id.is_empty() {
                prof_id
            } else {
                app.settings.active_profile.clone().unwrap_or_default()
            };
            if let Some(prof) = app.catalog.profiles.iter().find(|p| p.id == target_id) {
                match xray::build_runtime_config(prof, &app.settings) {
                    Ok(cfg) => send_ui(
                        &proxy,
                        json!({
                            "type": "configPreview",
                            "json": serde_json::to_string_pretty(&cfg).unwrap_or_default(),
                            "revealed": input == "reveal"
                        }),
                    ),
                    Err(e) => send_ui(&proxy, json!({ "type": "configPreview", "error": e })),
                }
            } else {
                send_ui(&proxy, json!({ "type": "configPreview", "error": "Профиль не выбран." }));
            }
        }

        "exportProfile" => {
            let app = state.lock().unwrap();
            if let Some(prof) = app.catalog.profiles.iter().find(|p| p.id == prof_id) {
                let mode = if input == "copy" { "copy" } else { "qr" };
                if mode == "copy" {
                    write_linux_clipboard(&prof.source);
                }
                send_ui(
                    &proxy,
                    json!({
                        "type": "exportedProfile",
                        "mode": mode,
                        "Id": prof.id,
                        "Name": prof.name,
                        "Source": prof.source
                    }),
                );
            }
        }

        "readClipboard" => {
            let text = read_linux_clipboard();
            let target = if input == "dialog" { "dialog" } else { "bar" };
            send_ui(&proxy, json!({ "type": "clipboardText", "text": text, "target": target }));
        }

        "openUrl" | "openRelease" => {
            let url = if action == "openRelease" {
                "https://github.com/wifitldev/v2crackpc/releases"
            } else {
                input.as_str()
            };
            if url.starts_with("https://") || url.starts_with("http://") {
                let _ = Command::new("xdg-open").arg(url).spawn();
            }
        }

        "checkUpdate" => {
            let proxy_c = proxy.clone();
            let via_proxy = {
                let app = state.lock().unwrap();
                if app.connected && app.settings.mode == ProxyMode::Proxy {
                    Some(app.settings.http_port)
                } else {
                    None
                }
            };
            rt.spawn(async move {
                let mut builder = reqwest::Client::builder()
                    .http1_only()
                    .timeout(std::time::Duration::from_secs(10))
                    .user_agent("v2crackPC-Linux");
                if let Some(port) = via_proxy {
                    if let Ok(p) = reqwest::Proxy::all(format!("http://127.0.0.1:{}", port)) {
                        builder = builder.proxy(p);
                    }
                }
                let client = match builder.build() {
                    Ok(c) => c,
                    Err(e) => {
                        send_ui(&proxy_c, json!({ "type": "updateResult", "error": e.to_string() }));
                        return;
                    }
                };
                match client
                    .get("https://api.github.com/repos/wifitldev/v2crackpc/releases?per_page=10")
                    .send()
                    .await
                {
                    Ok(resp) if resp.status().is_success() => {
                        let body = resp.text().await.unwrap_or_default();
                        let releases: Vec<Value> = serde_json::from_str(&body).unwrap_or_default();
                        // Pick highest SemVer non-draft release containing a Linux asset (.deb / .tar.gz)
                        let mut best_tag = String::new();
                        for rel in releases {
                            if rel.get("draft").and_then(|v| v.as_bool()) == Some(true) {
                                continue;
                            }
                            let has_linux = rel
                                .get("assets")
                                .and_then(|a| a.as_array())
                                .map(|arr| {
                                    arr.iter().any(|asset| {
                                        let n = asset
                                            .get("name")
                                            .and_then(|v| v.as_str())
                                            .unwrap_or("")
                                            .to_lowercase();
                                        n.contains("linux") && (n.ends_with(".deb") || n.ends_with(".tar.gz"))
                                    })
                                })
                                .unwrap_or(false);
                            if !has_linux {
                                continue;
                            }
                            let tag = rel
                                .get("tag_name")
                                .and_then(|v| v.as_str())
                                .unwrap_or("")
                                .trim_start_matches(['v', 'V'])
                                .to_string();
                            if !tag.is_empty()
                                && (best_tag.is_empty()
                                    || compare_semver(&tag, &best_tag) == std::cmp::Ordering::Greater)
                            {
                                best_tag = tag;
                            }
                        }
                        if !best_tag.is_empty() {
                            let has_update =
                                compare_semver(&best_tag, APP_VERSION) == std::cmp::Ordering::Greater;
                            send_ui(
                                &proxy_c,
                                json!({
                                    "type": "updateResult",
                                    "hasUpdate": has_update,
                                    "current": APP_VERSION,
                                    "latest": best_tag
                                }),
                            );
                        } else {
                            send_ui(
                                &proxy_c,
                                json!({
                                    "type": "updateResult",
                                    "hasUpdate": false,
                                    "current": APP_VERSION,
                                    "latest": APP_VERSION
                                }),
                            );
                        }
                    }
                    Ok(resp) => {
                        send_ui(
                            &proxy_c,
                            json!({ "type": "updateResult", "error": format!("GitHub HTTP {}", resp.status().as_u16()) }),
                        );
                    }
                    Err(_) => {
                        send_ui(
                            &proxy_c,
                            json!({ "type": "updateResult", "error": "Не удалось проверить обновления." }),
                        );
                    }
                }
            });
        }

        "setAutostart" => {
            let enable = input == "true" || input == "1";
            let p = autostart_path();
            if enable {
                if let Some(parent) = p.parent() {
                    let _ = std::fs::create_dir_all(parent);
                }
                let exe = std::env::current_exe()
                    .map(|e| e.to_string_lossy().to_string())
                    .unwrap_or_else(|_| "v2crack-linux".into());
                let desktop = format!(
                    "[Desktop Entry]\nType=Application\nName=v2crackPC Linux\nExec={}\nX-GNOME-Autostart-enabled=true\n",
                    exe
                );
                let _ = std::fs::write(&p, desktop);
            } else {
                let _ = std::fs::remove_file(&p);
            }
            send_ui(
                &proxy,
                json!({ "type": "hostInfo", "autostart": autostart_path().is_file(), "version": APP_VERSION, "os": "Linux" }),
            );
        }

        _ => {}
    }
}

fn main() -> wry::Result<()> {
    // Clean up any orphaned TUN routes/interface left behind after a previous crash or SIGKILL
    if xray::has_orphan_tun() {
        xray::stop_tun_helper();
    }

    // Prevent blank/black WebKitGTK rendering on virtual GPUs (Hyper-V / llvmpipe)
    if std::env::var_os("WEBKIT_DISABLE_DMABUF_RENDERER").is_none() {
        std::env::set_var("WEBKIT_DISABLE_DMABUF_RENDERER", "1");
    }

    let rt = Arc::new(tokio::runtime::Runtime::new().expect("tokio runtime"));
    let state = Arc::new(Mutex::new(AppState {
        catalog: storage::load_catalog(),
        settings: storage::load_settings(),
        xray_child: None,
        connected: false,
        importing: false,
    }));

    let event_loop = EventLoopBuilder::<UserEvent>::with_user_event().build();
    let proxy = event_loop.create_proxy();

    let win_icon = WindowIcon::from_rgba(ICON_RGBA.to_vec(), 64, 64).ok();
    let window = WindowBuilder::new()
        .with_title("v2crackPC Linux")
        .with_window_icon(win_icon)
        .with_inner_size(LogicalSize::new(1080.0, 720.0))
        .with_min_inner_size(LogicalSize::new(780.0, 560.0))
        .build(&event_loop)
        .expect("build window");

    let tray_service = ksni::TrayService::new(V2CrackTray {
        proxy: proxy.clone(),
        connected: false,
    });
    let tray_handle = tray_service.handle();
    tray_service.spawn();

    // Background 1s traffic sampler + live Xray log tailer
    {
        let st_t = state.clone();
        let pr_t = proxy.clone();
        rt.spawn(async move {
            let mut was_online = false;
            let mut base_rx = 0u64;
            let mut base_tx = 0u64;
            let mut prev_rx = 0u64;
            let mut prev_tx = 0u64;
            let mut log_offset: usize = 0;
            loop {
                tokio::time::sleep(std::time::Duration::from_secs(1)).await;
                let (online, is_tun, debug_logs) = {
                    let app = st_t.lock().unwrap();
                    (app.connected, app.settings.mode == ProxyMode::Tun, app.settings.debug_logs)
                };
                if online {
                    let (rx, tx) = read_net_bytes(is_tun);
                    if !was_online {
                        base_rx = rx;
                        base_tx = tx;
                        prev_rx = rx;
                        prev_tx = tx;
                        log_offset = 0;
                        was_online = true;
                    }
                    let drx = rx.saturating_sub(prev_rx);
                    let dtx = tx.saturating_sub(prev_tx);
                    prev_rx = rx;
                    prev_tx = tx;
                    let total_rx = rx.saturating_sub(base_rx);
                    let total_tx = tx.saturating_sub(base_tx);
                    send_ui(
                        &pr_t,
                        json!({
                            "type": "traffic",
                            "sample": {
                                "DownloadRate": drx,
                                "UploadRate": dtx,
                                "Received": total_rx,
                                "Sent": total_tx
                            }
                        }),
                    );
                    if debug_logs {
                        if let Ok(content) = std::fs::read_to_string("/tmp/v2crack-xray.log") {
                            if content.len() < log_offset {
                                log_offset = 0;
                            }
                            if content.len() > log_offset {
                                let chunk = &content[log_offset..];
                                log_offset = content.len();
                                for line in chunk.lines().take(40) {
                                    let l = line.trim();
                                    if !l.is_empty() {
                                        send_ui(&pr_t, json!({ "type": "log", "message": l }));
                                    }
                                }
                            }
                        }
                    }
                } else {
                    was_online = false;
                    log_offset = 0;
                }
            }
        });
    }

    let ipc_proxy = proxy.clone();
    let vbox = window.default_vbox().expect("GTK default vbox");
    let webview = WebViewBuilder::new()
        .with_custom_protocol("v2crack".into(), |_id, req| {
            let path = req.uri().path();
            let (body, mime) = match path {
                "/lucide.min.js" => (LUCIDE_JS, "application/javascript; charset=utf-8"),
                "/qr.js" => (QR_JS, "application/javascript; charset=utf-8"),
                _ => (INDEX_HTML, "text/html; charset=utf-8"),
            };
            Response::builder()
                .status(200)
                .header("Content-Type", mime)
                .body(body.to_vec().into())
                .unwrap()
        })
        .with_initialization_script(BRIDGE_INIT_SCRIPT)
        .with_ipc_handler(move |req| {
            let _ = ipc_proxy.send_event(UserEvent::IpcFromUi(req.body().to_string()));
        })
        .with_url("v2crack://localhost/index.html")
        .build_gtk(vbox)?;

    event_loop.run(move |event, _, control_flow| {
        *control_flow = ControlFlow::Wait;
        match event {
            Event::UserEvent(UserEvent::SendToUi(val)) => {
                if val.get("type").and_then(|v| v.as_str()) == Some("status") {
                    let online = val.get("state").and_then(|v| v.as_str()) == Some("online");
                    tray_handle.update(move |tray| tray.connected = online);
                }
                if let Ok(json_str) = serde_json::to_string(&val) {
                    let js = format!("window.__v2cDispatch && window.__v2cDispatch({});", json_str);
                    let _ = webview.evaluate_script(&js);
                }
            }
            Event::UserEvent(UserEvent::IpcFromUi(raw)) => {
                handle_ipc(raw, state.clone(), rt.clone(), proxy.clone());
            }
            Event::UserEvent(UserEvent::ShowWindow) => {
                window.set_visible(true);
                window.set_focus();
            }
            Event::UserEvent(UserEvent::TrayToggleConnect) => {
                let js = "window.__v2cDispatch && window.__v2cDispatch({type:'trayToggle'});";
                let _ = webview.evaluate_script(js);
            }
            Event::UserEvent(UserEvent::QuitApp) => {
                let mut app = state.lock().unwrap();
                stop_vpn_locked(&mut app);
                *control_flow = ControlFlow::Exit;
            }
            Event::WindowEvent {
                event: WindowEvent::CloseRequested,
                ..
            } => {
                // Hide to system tray on close; Exit via tray menu stops Xray & restores proxy
                window.set_visible(false);
            }
            _ => {}
        }
    });
}
