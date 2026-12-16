# Проверка распакованного Linux-сервера до установки

Сначала независимо сверьте хеш пакета и его имя, версию и архитектуру.
Запускайте только доверенную сборку от непривилегированного пользователя на
Linux. Для smoke нужны Bash, Python 3, curl с поддержкой HTTP/2,
инструменты PostgreSQL 17 (`initdb`, `pg_ctl`, `createdb` в PATH или
`PG_BIN`) и системные библиотеки, объявленные пакетом. Отдельный .NET SDK
или runtime не используется.

```bash
(
    set -e
    archive="$PWD/artifacts/linux/retail-server_0.1.0_amd64.deb"
    unpacked=$(mktemp -d)
    trap 'rm -rf -- "$unpacked"' EXIT
    dpkg-deb --extract "$archive" "$unpacked"
    PG_BIN=/usr/lib/postgresql/17/bin bash tools/operations/smoke-linux-server.sh \
        "$unpacked/opt/retail/Retail.Server/Retail.Server"
)
```

Для распакованного RPM передайте тот же путь к `Retail.Server`. Скрипт
вызовет исполняемый файл напрямую, вне каталога пакета, с чистым окружением,
временной БД и случайными портами на loopback. Установка пакета, systemd,
сайтные БД, оборудование и внешние контуры не используются. Пакет остаётся
неизменным.

Успех означает, что по HTTP/2 `/health/live` и `/health/ready` вернули
`200 Healthy`. После остановки временной PostgreSQL liveness всё ещё даёт
`200`, readiness даёт `503 Unhealthy`, а после запуска БД readiness снова
даёт `200`. Сервер штатно останавливается по SIGTERM в пределах 15 секунд.
Скрипт останавливает временную PostgreSQL и удаляет временные данные; при
невозможности остановить её сообщает об ошибке и сохраняет каталог, чтобы
не удалять файлы ещё работающей БД. Smoke не заменяет проверку установки
службы или приёмку на целевой ОС.
