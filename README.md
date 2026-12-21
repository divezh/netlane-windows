<p align="center"><img src="assets/icon.png" width="80" alt="Netlane"></p>

# Netlane для Windows

VPN-клиент на базе [TrustTunnel](https://github.com/TrustTunnel/TrustTunnelClient): подписки, наборы правил для сайтов и программ, Kill Switch. Windows 10 и 11 (x64). Версия для Mac — [netlane-macos](https://github.com/divezh/netlane-macos).

<p align="center"><img src="assets/screenshots/windows-client.png" width="760" alt="Главное окно Netlane"></p>

## Установка

Скачайте **EXE-установщик из [последнего релиза](https://github.com/divezh/netlane-windows/releases/latest)**
и запустите его: программа и движок устанавливаются вместе, добавляется ярлык
«Netlane Connect» в меню «Пуск». Затем «Вставить» → ссылка подписки администратора
→ «Подключиться». Установка для текущего пользователя сохраняет подписки и правила.

Portable-вариант: скачайте
**[Netlane-windows-x64.zip](https://github.com/divezh/netlane-windows/releases/latest/download/Netlane-windows-x64.zip)**,
распакуйте целиком и запустите `Netlane.exe`.
Подробнее: [сборка и поведение установщика](clients/windows/installer/README.md).

Файлы не подписаны Authenticode. Если SmartScreen предупредит, нажмите «Подробнее» → «Выполнить в любом случае». Каждый архив подписан ключом владельца ([`netlane-release.pub`](netlane-release.pub), SHA-256 ключа `8c6ed42d…8a8136`); приложение ставит обновления только с этой подписью. Проверка вручную:

```powershell
openssl dgst -sha256 -verify netlane-release.pub -signature Netlane-windows-x64.zip.sig Netlane-windows-x64.zip
gh attestation verify .\Netlane-windows-x64.zip --repo divezh/netlane-windows
```

## Полезное

```powershell
Get-Content "$env:LOCALAPPDATA\Netlane\engine.log" -Tail 50 -Wait   # журнал VPN
Get-Content "$env:LOCALAPPDATA\Netlane\update.log"                  # журнал обновлений
explorer "$env:LOCALAPPDATA\Netlane"                                # настройки и подписки (зашифрованы DPAPI)

# другой VPN занял маршрут по умолчанию и Netlane не подключается (-Restore — вернуть как было)
powershell -ExecutionPolicy Bypass -File .\clients\windows\fix-other-vpn.ps1
```

**Рядом с другим VPN** (L2TP в офис, WireGuard, Tailscale, Throne): при подключении Netlane находит их адаптеры и оставляет им их сети и DNS, а прямой трафик отправляет по системным маршрутам, то есть в тот VPN, если маршрут его. Kill Switch на такой сеанс не включается: он отрезал бы соседний VPN. С набором «Только список через VPN» Kill Switch тоже не включается: там большая часть трафика идёт напрямую, и он отрезал бы её. Имена офисной сети, которые должен отвечать DNS того VPN, задайте в «Настройки → Подключение → Домены другого VPN»: `corp.local` или `corp.local=10.0.0.53`. WireGuard с `AllowedIPs = 0.0.0.0/0` сам блокирует весь трафик мимо себя — пропишите `0.0.0.0/1, 128.0.0.0/1`.

**Вместе с Throne** надёжнее всего режим прокси: «Настройки → Подключение → Прокси SOCKS5 вместо системного VPN». Netlane не создаёт туннель и не просит прав администратора, а слушает `127.0.0.1:2088` (порт меняется там же). В Throne добавьте исходящий SOCKS5 на этот адрес и направьте в него нужные сайты, а процесс `trusttunnel_client.exe` пустите напрямую, иначе соединение Netlane с сервером пойдёт по кругу через Throne. Правила программ Netlane в этом режиме не действуют: какие программы идут в прокси, решает Throne.

Правило программы — имя файла, например `chrome.exe`, или полный путь к нему. В панели те же правила действуют и на Mac: там `Google Chrome.exe` означает процесс `Google Chrome` вместе с его Helper-процессами.

**Удаление:** значок в трее → «Выход», затем «Параметры Windows → Приложения →
Netlane Connect → Удалить». Подписки и правила сохраняются в
`%LOCALAPPDATA%\Netlane`; удалите эту папку отдельно, если они больше не нужны.
Для portable-копии удалите папку с программой. Если остался её автозапуск:

```powershell
Remove-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -Name Netlane -ErrorAction SilentlyContinue
```

## Сборка

Клиент: C#, WinForms, .NET Framework 4.8, без NuGet.

```powershell
powershell -ExecutionPolicy Bypass -File clients\windows\build.ps1 -DownloadEngine
```

Так собирается клиент с официальным движком, в нём не работают правила программ и DNS через VPN для всех запросов. Полный движок — TrustTunnel 1.3.0 с патчами из `clients/windows/upstream` (`0001` — правила программ и Kill Switch, `0003` — DNS через VPN, `0004` — работа рядом с другими VPN, `0006` — маршруты через другие серверы подписки, `0007` — прямой трафик рядом с L2TP, `0008` — быстрый отказ для IPv6). Его собирает Actions (`build-engine-ci.ps1`), а локально — `build-routed-engine.ps1` в окружении MSVC с Conan, CMake, Ninja, NASM, GNU Make и Git Bash. Для проверок также нужны Node.js с `markdownlint-cli` (`npm install -g markdownlint-cli`) и clang-format 21 (`python -m pip install 'clang-format>=21,<22'`). Скрипт запускает сборку, C++/Rust-тесты и линтеры. После этого `build.ps1` сам возьмёт собранный движок.

Релиз: поднять `Program.Version` и AssemblyVersion, добавить раздел в CHANGELOG, опубликовать релиз `vX.Y.Z`. Actions соберёт архив. Установленные клиенты скачают его сами и поставят через сутки после публикации (`UpdatePolicy`), а по кнопке «Обновить» — сразу. Плохой релиз за эти сутки замените следующим.

[MIT](LICENSE) · [сторонние компоненты](THIRD_PARTY_NOTICES.md) · об уязвимостях пишите приватно через [Security advisories](https://github.com/divezh/netlane-windows/security/advisories/new)
