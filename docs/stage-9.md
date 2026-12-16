# Этап 9. Упаковка для Linux x64

**Статус: подготовка, не релиз v1.0.** Скрипт создаёт DEB для сервера, кассы и, при наличии проекта, АРМ. Регистрация автозапуска и выбор конфигурации остаются явными действиями администратора. Установщик не создаёт пользователя PostgreSQL, не меняет чужую БД и не запускает службы в процессе сборки.

## Сборка

На Linux x64 с .NET 10 SDK, Bash и dpkg-deb из корня репозитория:

```bash
bash tools/operations/build-deb.sh 0.1.0 artifacts/linux
dpkg-deb --contents artifacts/linux/retail-server_0.1.0_amd64.deb
sha256sum artifacts/linux/*.deb
```

Указывается версия тестовой сборки, не итоговая версия релиза. По умолчанию вызывается `dotnet publish -c Release -r linux-x64 --self-contained true`. Дополнительный третий аргумент — каталог уже опубликованных доверенных приложений с подкаталогами `Retail.Server`, `Retail.Register.Desktop`, `Retail.BackOffice.Desktop`. Не используйте каталог с секретами или пользовательским кешем. При наличии пакета с тем же именем сборка останавливается.

## Тестовый узел

1. Сверьте хеши по доверенному каналу, проверьте зависимости на целевом дистрибутиве. Установите PostgreSQL 17, создайте отдельную БД и роль. На сервере выполните `sudo apt install ./artifacts/linux/retail-server_0.1.0_amd64.deb`. На рабочих местах аналогично установите нужные пакеты `retail-register` и `retail-backoffice`.
2. В файле `/etc/retail/server.env` (владелец root, режим 0600) задайте параметры по [README](../README.md): `ConnectionStrings__Journal`, `RetailAdmin__Login`, `RetailAdmin__Password` в синтаксисе systemd EnvironmentFile, по одному на строку. Не включайте пароль в аргументы команд или журнал. Для удалённых клиентов нужен endpoint HTTPS с HTTP/2 и сертификатом, доступным службе. Без него тестируйте на localhost. Каталоги приложения в /opt не предназначены для записи; рабочая папка службы — /var/lib/retail.
3. После проверки конфигурации выполните:

   ```bash
   sudo systemctl daemon-reload
   sudo systemctl enable --now retail-server.service
   systemctl status retail-server.service
   journalctl -u retail-server.service -n 40
   ```

4. Проверьте вход кассира и получение остатков, затем удалите переменные первоначального администратора из защищённого файла и перезапустите службу. Запускайте GUI из меню рабочего стола в графическом сеансе. Для демо без соединения с рабочей БД: `/opt/retail/Retail.Register.Desktop/Retail.Register.Desktop --demo`.
5. Для обновлений и возврата предыдущей версии используйте [регламент этапа 5](stage-5.md). Не оставляйте таймер бэкапа работающим во время смены источника.

## Плановые копии

Нужны systemd с LoadCredential, Python 3.10+, age и клиенты PostgreSQL 17 в PATH службы. В `/etc/retail/backup.env` задайте PGHOST, PGPORT, PGUSER, PGDATABASE и AGE_RECIPIENT. Подготовьте `/etc/retail/pgpass` в формате PostgreSQL. Оба файла должны принадлежать root и иметь права 0600. Не размещайте закрытый ключ age на сервере.

Сначала запустите `sudo systemctl start retail-backup.service`. Проверьте квитанцию через `sudo journalctl -u retail-backup.service -n 20`, архив в `/var/lib/retail-backup` и контрольное восстановление на отдельном узле. Только после этого включите `sudo systemctl enable --now retail-backup.timer` (02:15 местного времени с разбросом до 5 минут и запуском после пропуска). Архивы не удаляются автоматически. Нужны внешнее хранение, защищённый журнал квитанций, регламент ротации и контроль свободного места.

## Границы проверки

В изолированной среде проверены упаковка трёх DEB из тестовых исполняемых файлов, их распаковка и разбор unit-файлов через systemd-analyze verify с перенаправлением ExecStart в стендовый каталог. Это не проверка установки приложений на Astra Linux или ALT. Для приёмки нужны итоговый прогон self-contained публикации и установки, реальные драйверы устройств, КЭП, УТМ, полный набор сценариев на Linux, сравнение с Windows, отзыв действующей точки Linux и результаты пилота. Сборка RPM, процессы релизной поддержки и обучение ещё не проверены.
