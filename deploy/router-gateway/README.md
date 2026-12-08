# WireGuard на AX55 через Windows-ПК

Экспериментальная настройка, не завершённый установщик. Сначала прочитать
[текущее состояние и ограничения](../../HANDOFF.md).

Шлюз принимает WireGuard и передаёт трафик в SOCKS5 уже работающего клиента.
Он не создаёт Windows VPN-адаптер, не включает ICS и не меняет маршруты ОС.
Однако **включение профиля на самом роутере меняет его маршрутизацию**:
предыдущий полный профиль нарушал доступ исходного ПК к интернету.
Даже диагностический профиль не является гарантией от бага роутера.

## Подготовка другого Windows-ПК

1. ПК должен быть в домашней LAN AX55 и оставаться включённым без сна.
   Узнать актуальные LAN IP ПК/роутера/подсеть, не подставлять старые автоматически.
   Для постоянной работы потребуется резервирование адреса ПК в DHCP роутера.
2. Собрать клиент, отдельно импортировать подписку и подключиться к рабочей ноде.
   Убедиться, что SOCKS5 слушает `127.0.0.1:10808`.
3. Для Python-генератора нужна библиотека `cryptography`:
   `python -m pip install cryptography`.
4. Создать локальный `out/router-gateway` с доступом только текущему пользователю,
   SYSTEM и Administrators **до** генерации ключей.
5. Скачать официальный
   [sing-box 1.14.8](https://github.com/SagerNet/sing-box/releases/tag/v1.14.8),
   архив `sing-box-1.14.8-windows-amd64.zip`.
   SHA256 архива:
   `2d92eebbfe43cba7830eabac506309a97bf7ba6b2e8ba54543dc49baf3fb84f6`.
   Извлечь `sing-box.exe` как `out/router-gateway/router-gateway.exe`.
   Проверенный SHA256 EXE:
   `3d017d140f8036abbadb1d66da82511a79db26312e46b2df03f19ec89f5cec1f`.
   Не использовать имя `xray.exe`: процесс шлюза должен управляться отдельно.

Пример генерации **только для исходной сети**:

```powershell
python deploy/router-gateway/prepare.py --listen-ip 192.168.0.180 --router-ip 192.168.0.1 --lan-cidr 192.168.0.0/24 --profile diagnostic
& deploy/router-gateway/Gateway.ps1 -Action Status
```

Ключи создаются локально и сохраняются для повторной генерации. Конфигурация
проверяется настоящим sing-box до замены. Диагностический импорт:
`out/router-gateway/Archer-AX55-DIAGNOSTIC.conf`, без DNS,
с `AllowedIPs=10.77.55.1/32, 1.1.1.1/32`.
Импортировать новым профилем `PC-test`, **сначала оставить выключенным**.
Проверить список клиентов; исходный ПК в него не включать.
Не использовать одновременно два профиля с одними WireGuard-ключами.

## Управление

Только для правила брандмауэра нужен PowerShell **от администратора**:

```powershell
& deploy/router-gateway/Gateway.ps1 -Action OpenFirewall
```

Правило разрешает только UDP-порт шлюза от LAN IP роутера к указанному IP ПК.
Фактический listener sing-box слушает wildcard; ограничение обеспечивает
брандмауэр. Не открывать этот UDP-порт всему интернету.

```powershell
& deploy/router-gateway/Gateway.ps1 -Action Start
& deploy/router-gateway/Gateway.ps1 -Action Status
& deploy/router-gateway/Gateway.ps1 -Action Stop
# При необходимости, из административного PowerShell:
& deploy/router-gateway/Gateway.ps1 -Action CloseFirewall
```

`Stop` останавливает только принадлежащий скрипту процесс шлюза.
Автозапуск пока не установлен. Логи: `out/router-gateway/gateway.log`,
`stdout.log`, `stderr.log`. В конфигурациях и `keys.json` есть приватные ключи:
не добавлять их в Git, чат или публичный отчёт.

## Проверки

```powershell
python deploy/router-gateway/verify.py
```

Тест использует отдельные процессы и одноразовые ключи: WireGuard через loopback,
DNS/DoH, SOCKS UDP, HTTPS/IP, загрузка 1 МиБ, отсутствие прямого обхода при
недоступном SOCKS; сравнивает PID VPN, системный прокси и default routes.
Он **не проверяет** маршруты/доступность реального AX55 и Windows Firewall
для пакетов с роутера. Для этого нужны импорт профиля и контролируемый тест
одного устройства: `https://1.1.1.1/cdn-cgi/trace`.

`watch_home_network.py` только читает сеть при подключении к домашней Wi-Fi,
пишет один снимок в локальный `out/` и завершается. Он не чинит маршруты.
Полный профиль генерируется только явным `--profile internet`; пока его
включение не подтверждено безопасным для реального AX55.
