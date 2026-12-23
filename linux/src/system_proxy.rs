use std::process::Command;

/// Enables Linux desktop system HTTP/SOCKS proxy (GNOME / KDE).
pub fn enable_system_proxy(http_port: u16, socks_port: u16) -> String {
    let mut applied = Vec::new();

    // GNOME (gsettings)
    if Command::new("which")
        .arg("gsettings")
        .output()
        .map(|o| o.status.success())
        .unwrap_or(false)
    {
        let _ = Command::new("gsettings")
            .args(["set", "org.gnome.system.proxy", "mode", "manual"])
            .status();
        let _ = Command::new("gsettings")
            .args(["set", "org.gnome.system.proxy.http", "host", "127.0.0.1"])
            .status();
        let _ = Command::new("gsettings")
            .args([
                "set",
                "org.gnome.system.proxy.http",
                "port",
                &http_port.to_string(),
            ])
            .status();
        let _ = Command::new("gsettings")
            .args(["set", "org.gnome.system.proxy.https", "host", "127.0.0.1"])
            .status();
        let _ = Command::new("gsettings")
            .args([
                "set",
                "org.gnome.system.proxy.https",
                "port",
                &http_port.to_string(),
            ])
            .status();
        let _ = Command::new("gsettings")
            .args(["set", "org.gnome.system.proxy.socks", "host", "127.0.0.1"])
            .status();
        let _ = Command::new("gsettings")
            .args([
                "set",
                "org.gnome.system.proxy.socks",
                "port",
                &socks_port.to_string(),
            ])
            .status();
        let _ = Command::new("gsettings")
            .args([
                "set",
                "org.gnome.system.proxy",
                "ignore-hosts",
                "['localhost', '127.0.0.0/8', '::1', '10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16']",
            ])
            .status();
        applied.push("GNOME");
    }

    // KDE Plasma (kwriteconfig6 / kwriteconfig5)
    for ktool in ["kwriteconfig6", "kwriteconfig5"] {
        if Command::new("which")
            .arg(ktool)
            .output()
            .map(|o| o.status.success())
            .unwrap_or(false)
        {
            let _ = Command::new(ktool)
                .args(["--file", "kioslaverc", "--group", "Proxy Settings", "--key", "ProxyType", "1"])
                .status();
            let _ = Command::new(ktool)
                .args([
                    "--file",
                    "kioslaverc",
                    "--group",
                    "Proxy Settings",
                    "--key",
                    "httpProxy",
                    &format!("http://127.0.0.1:{}", http_port),
                ])
                .status();
            let _ = Command::new(ktool)
                .args([
                    "--file",
                    "kioslaverc",
                    "--group",
                    "Proxy Settings",
                    "--key",
                    "httpsProxy",
                    &format!("http://127.0.0.1:{}", http_port),
                ])
                .status();
            let _ = Command::new(ktool)
                .args([
                    "--file",
                    "kioslaverc",
                    "--group",
                    "Proxy Settings",
                    "--key",
                    "socksProxy",
                    &format!("socks://127.0.0.1:{}", socks_port),
                ])
                .status();
            let _ = Command::new(ktool)
                .args([
                    "--file",
                    "kioslaverc",
                    "--group",
                    "Proxy Settings",
                    "--key",
                    "NoProxyFor",
                    "localhost,127.0.0.0/8,::1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16",
                ])
                .status();
            let _ = Command::new("dbus-send")
                .args([
                    "--type=signal",
                    "/KIO/Scheduler",
                    "org.kde.KIO.Scheduler.reparseSlaveConfiguration",
                    "string:",
                ])
                .status();
            applied.push("KDE");
            break;
        }
    }

    if applied.is_empty() {
        format!("Local proxy ready on 127.0.0.1:{} (HTTP) / :{} (SOCKS5)", http_port, socks_port)
    } else {
        format!("System proxy enabled ({}) on 127.0.0.1:{}", applied.join("+"), http_port)
    }
}

/// Disables Linux desktop system proxy cleanly.
pub fn disable_system_proxy() {
    let _ = Command::new("gsettings")
        .args(["set", "org.gnome.system.proxy", "mode", "none"])
        .status();
    for ktool in ["kwriteconfig6", "kwriteconfig5"] {
        let _ = Command::new(ktool)
            .args(["--file", "kioslaverc", "--group", "Proxy Settings", "--key", "ProxyType", "0"])
            .status();
    }
    let _ = Command::new("dbus-send")
        .args([
            "--type=signal",
            "/KIO/Scheduler",
            "org.kde.KIO.Scheduler.reparseSlaveConfiguration",
            "string:",
        ])
        .status();
}
