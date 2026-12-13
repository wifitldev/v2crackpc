# v2crackPC

VPN-клиент для **Windows 10 / 11 x64** и **Linux x64** на базе **Xray 26** с интерфейсом в стиле Material 3.

- **Скачать (Windows + Linux):** [Releases](https://github.com/wifitldev/v2crackpc/releases)
- **Версия для Android (V2CrackNG) и Telegram-канал:** [t.me/v2crackNG](https://t.me/v2crackNG)
- **Версия для роутеров OpenWrt:** [wifitldev/v2crack-openwrt](https://github.com/wifitldev/v2crack-openwrt)

---

## Возможности

- **Два режима подключения:**
  - **Системный прокси** — локальный HTTP-прокси (порт `10809` по умолчанию) с автоматическим `ProxyOverride` для локальных адресов и восстановлением прежних настроек Windows при выходе.
  - **TUN** — системный виртуальный адаптер (требует прав администратора; в интерфейсе есть кнопка быстрого перезапуска от имени администратора).
- **Удобная работа с профилями и подписками:**
  - Встроенная группа **Community** (автоматически подгружается на первом запуске) и **Одиночные конфиги**.
  - Поиск, сортировка по задержке, выбор самого быстрого сервера, переключение сервера в 1 клик, закрепление, перемещение и удаление одиночных конфигов.
  - Импорт ссылок, Base64, подписок и нативного Xray JSON (включая вставку из буфера обмена), экспорт в буфер и локальный **QR-код**.
  - Поддержка заголовков подписок (`Subscription-Userinfo`, `Profile-Title`, `Profile-Update-Interval`) и настраиваемое автообновление.
- **Пинг и диагностика:**
  - TCP, ICMP, `Proxy GET/HEAD` (через ядро) и отдельный TURN/DTLS-тест для WDTT/qWDTT.
  - Счётчики скорости и трафика за сеанс, проверка внешнего IP и страны, просмотр итогового Xray JSON (с маскированием секретов), подробные логи без утечки токенов и ссылок подписок.
- **Гибкая маршрутизация:**
  - Встроенное окно маршрутизации с вкладками **«Программы»** (правила по запущенным `.exe` / процессам Linux: напрямую, через VPN или блокировка) и **«Домены и IP»**.
  - Режимы по умолчанию (`Из профиля`, `Через VPN`, `Напрямую`, `Блокировать`), доменные стратегии Xray (`AsIs`, `IPIfNonMatch`, `IPOnDemand`), обход локальных сетей, пресеты по странам (`geosite` / `geoip`) и живая проверка синтаксиса правил.
- **Оформление и системный трей:**
  - Готовые темы, раздельная настройка цветов (кнопки, панели, навигация, фон), пользовательские обои, прозрачность панелей и 10 языков интерфейса.
  - Иконка трея со статусом подключения, автозапуск с Windows (`--minimized`), автоподключение и проверка обновлений на GitHub.

---

## Поддерживаемые протоколы

| Протокол / транспорт | Статус |
|---|---|
| **VLESS, VMess, Trojan, Shadowsocks** | Полная поддержка (включая TLS `pcs`/`vcn`, gRPC `multiMode`/`authority`, XHTTP `extra`) |
| **WireGuard, Hysteria 2** | Подключение через Xray (включая `mport` port hopping и `pinSHA256` для Hysteria 2) |
| **MASQUE** | Импорт и подключение через нативный JSON Xray |
| **Транспорты** | TCP/RAW, WebSocket, gRPC, XHTTP, HTTPUpgrade, базовый mKCP |
| **`group://`** | Автовыбор сервера (`leastPing`, `leastLoad`, `random`, `roundRobin`) |
| **WDTT / qWDTT** | Экспериментальный импорт и TURN/DTLS-пинг (подключение в работе) |
| **AmneziaWG** | Импорт из `vpn://` и ICMP-проверка (подключение в работе) |
| **Hysteria 1, TUIC, ShadowsocksR** | Не поддерживаются встроенным Xray 26 |

---

## Установка

### Windows x64
1. **`v2crackPC-Setup.exe`** — стандартный установщик Windows (можно поставить для текущего пользователя без прав администратора или для всех пользователей). Данные хранятся в `%LOCALAPPDATA%\v2crackPC`.
2. **`v2crackPC-Portable-x64.zip`** — портативная версия без установки. Распакуй в любую папку и запускай `v2crackPC.exe`: при наличии файла `portable.flag` все профили, настройки и данные WebView2 хранятся прямо в подпапке `data\`.

Для работы интерфейса требуется **Microsoft Edge WebView2 Runtime** (предустановлен в Windows 11 и большинстве версий Windows 10).

### Linux x64 (Ubuntu 24.04+, Debian 13, Mint, Fedora, Arch)
1. **`v2crackPC-Linux-x64.deb`** — пакет для Ubuntu / Debian / Linux Mint (уже включает `xray`, `geoip.dat`, `geosite.dat`, иконку и ярлык в меню):
   ```sh
   sudo apt install ./v2crackPC-Linux-x64.deb
   ```
2. **`v2crackPC-Linux-x64.tar.gz`** — портативная версия для Arch, Fedora и других дистрибутивов (распакуй и запусти `./v2crack-linux`; требуется системный `webkit2gtk-4.1`).

Linux-клиент написан на **Rust + WebKitGTK (`wry` / `tao`)** с тем же Material 3 интерфейсом, системным треем (`ksni`), автонастройкой прокси GNOME/KDE и режимом TUN через `pkexec`. Проверка обновлений на Linux отслеживает только релизы с Linux-пакетами.

---

## Структура репозитория

| Путь | Назначение |
|---|---|
| `v2crackPC.cs` | Окно WinForms, трей, WebView2-мост, автозапуск и проверка обновлений |
| `ConnectionController.cs` | Запуск/остановка ядра, маршрутизация, системный прокси Windows и TUN |
| `ProfileImporter.cs` | Импорт ссылок/JSON/подписок, генерация конфигов Xray, пинг |
| `CoreTrafficMonitor.cs` | Сбор счётчиков скорости и объёма трафика |
| `ui/` | Интерфейс Windows (`index.html`, `lucide.min.js`, `qr.js`) |
| `linux/` | Нативный Linux-клиент на Rust + WebKitGTK (`Cargo.toml`, `src/`, `ui/`) |
| `v2crackPC.iss` | Скрипт установщика Inno Setup 6 |
| `build-installer.ps1` | Сборка `v2crackPC-Setup.exe` и `v2crackPC-Portable-x64.zip` |

---

## Сборка из исходников (Windows x64)

Требуется встроенный в Windows .NET Framework 4.x (`csc.exe`), DLL WebView2 и папка `cores/` (`xray` + `qwdtt`) в каталоге `runtime\`.

Сборка `v2crackPC.exe`:

```powershell
$csc = Join-Path $env:windir 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$stage = Join-Path $PWD 'runtime'
& $csc /nologo /target:winexe /platform:x64 /codepage:65001 /win32icon:v2crackPC.ico "/out:$stage/v2crackPC.exe" `
  /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
  /reference:System.Web.dll /reference:System.Web.Extensions.dll `
  "/reference:$stage/Microsoft.Web.WebView2.Core.dll" `
  "/reference:$stage/Microsoft.Web.WebView2.WinForms.dll" `
  v2crackPC.cs ConnectionController.cs ProfileImporter.cs CoreTrafficMonitor.cs
```

Сборка установщика и портативного архива (требуется [Inno Setup 6](https://jrsoftware.org/isinfo.php)):

```powershell
.\build-installer.ps1 -Version 1.0.0-beta.1
```
