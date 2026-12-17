# Торгово-учётная система для розницы

Монорепозиторий содержит кассу с локальным каталогом, сервер с журналом событий и первые сценарии складского учёта.

- [Приёмочные сценарии и открытые работы этапа 0](docs/stage-0.md)
- [Складской учёт и приёмочные сценарии этапа 1](docs/stage-1.md)
- [Касса и приёмочные сценарии этапа 2](docs/stage-2.md)
- [Правила и очередь обмена для интеграций](docs/stage-3.md)
- [АРМ товароведа и бухгалтера](docs/stage-4.md) и [каноническая приёмка](docs/reception.md)
- [Установка и эксплуатация](docs/stage-5.md)
- [Миграция и управленческие выгрузки](docs/back-office.md)
- [Подготовка пилота и сверка](docs/stage-8.md) · [Linux-пакеты](docs/stage-9.md)
- [Матрица приёмки и открытые условия](docs/acceptance-status.md)
- [Предлагаемый стек и формат данных](docs/adr/0001-stack.md)
- [Результаты и методика замеров](docs/benchmarks.md)
- Шаблоны [спецификации](docs/templates/specification.md) и [ADR](docs/templates/adr.md)

## EXE для Windows

Комплект для Windows x64 включает `Retail.Register.Desktop.exe` (касса), `Retail.Server.exe` (сервер) и `Retail.BackOffice.Desktop.exe` (АРМ товароведа, бухгалтера и администратора). Комплект публикуется только по явному запросу. .NET входит в каждый EXE. Серверу нужна PostgreSQL. Чтобы подключить новую кассу и назначить PIN сотрудникам, откройте «Доступ к кассе» в АРМ под учётной записью администратора. Для чтения статуса ККТ ПОСЦЕНТР через USB VCOM используйте [диагностику через локальный COM](docs/poscenter-kkt-monitoring.md#локальный-com--usb-vcom).

Из корня репозитория запустите в PowerShell сценарий публикации с номером этапа.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Publish-Stage.ps1 -Stage 0
```

Файлы сохраняются в `artifacts/stage-N/win-x64/`. Для промежуточного комплекта добавьте `-Preview`. Он сохранится в `artifacts/stage-N-preview/win-x64/`. В GitHub Actions при ручном запуске CI укажите номер этапа. После сборки и проверок все три EXE будут доступны в артефакте запуска.

Касса из комплекта этапа 1 открывает форму входа. Укажите адрес сервера и личный логин. Остатки выбранного склада обновляются при входе и каждые 30 секунд. Кнопка «Обновить остатки» запускает обновление сразу. Администратор может создавать учётные записи в меню «Создать учётную запись».

Для сервера задайте параметры из раздела запуска ниже и откройте `Retail.Server.exe` из того же окна PowerShell. При первом запуске этапа 1 сервер создаёт администратора из `RetailAdmin__Login` и `RetailAdmin__Password`. Комплект этапа 0 содержит отдельную демонстрационную кассу.

## Быстрый запуск

Нужен .NET 10 SDK. Запускайте команды из корня репозитория.

```powershell
dotnet build Retail.slnx -c Release
dotnet test Retail.slnx -c Release --no-build
dotnet run --project src/Retail.Register.Desktop -c Release --no-build
```

Если SDK распакован в `.local/dotnet`, готовую сборку можно запустить из PowerShell напрямую.

```powershell
.\.local\dotnet\dotnet.exe .\src\Retail.Register.Desktop\bin\Release\net10.0\Retail.Register.Desktop.dll
```

В среде без права записи в профиль пользователя задайте `AVALONIA_TELEMETRY_OPTOUT=1` перед сборкой, как в CI. [Настройка Avalonia](https://github.com/AvaloniaUI/Avalonia.BuildServices#opting-out)

Чтобы открыть демонстрационную кассу с синтетическим каталогом из текущей сборки, передайте аргумент `--demo`. Введите `2000000000015` и нажмите Enter. Подойдёт USB-сканер в режиме клавиатуры с суффиксом Enter. Переменная `RETAIL_REGISTER_DATA` задаёт каталог для локального SQLite-кеша или демонстрационных данных.

Для текущего сенсорного режима см. [настройку PIN и работу с кассой](docs/register-pin-and-checkout.md).

## Рабочее место товароведа и бухгалтера

Из корня репозитория запустите АРМ после тестового сервера:

```powershell
dotnet run --project src/Retail.BackOffice.Desktop -c Release --no-build
```

Используйте личную учётную запись с ролью товароведа или бухгалтера. Тестовые
режимы не отправляют подписанные УПД или подтверждения в Меркурий. Для настоящей
приёмки и выпуска проверяйте требования [матрицы](docs/acceptance-status.md).

## Проверка журнала и нагрузочные замеры

Для журнала создайте отдельную базу PostgreSQL 17 и пользователя с правом создавать таблицы в её схеме. В первом терминале задайте строку подключения и запустите сервер. Значения `retail` для пользователя и `<пароль>` в примере замените параметрами вашей тестовой базы.

```powershell
$env:ConnectionStrings__Journal = 'Host=127.0.0.1;Port=5432;Database=retail_prototype;Username=retail;Password=<пароль>'
$env:RetailAdmin__Login = 'admin'
$env:RetailAdmin__Password = [System.Net.NetworkCredential]::new('', (Read-Host 'Пароль администратора (от 12 символов)' -AsSecureString)).Password
$env:Logging__LogLevel__Default = 'Warning'
dotnet run --project src/Retail.Server -c Release --no-build
```

После первого запуска администратор хранится в PostgreSQL. Для проверок API укажите действующие логин и пароль администратора в переменных `RetailAdmin__Login` и `RetailAdmin__Password` в терминале, из которого запускаете проверки.

Во втором терминале запустите оба замера.

```powershell
dotnet run --project tools/Retail.Benchmarks -c Release --no-build -- register .local/benchmark-register 2000
dotnet run --project tools/Retail.Benchmarks -c Release --no-build -- server http://127.0.0.1:5080 10000 16
dotnet run --project tools/Retail.Benchmarks -c Release --no-build -- access http://127.0.0.1:5080
```

Локальный gRPC использует HTTP/2, порт меняется через `JournalPort`. Для кассы на другом компьютере настройте HTTPS с HTTP/2 в разделе `Kestrel:Endpoints` сервера и укажите адрес HTTPS в окне входа. [Настройка HTTPS в Kestrel](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-10.0)

GitHub Actions собирает решение, запускает тесты и прогон кассы на Windows и Linux. Отдельная задача на Linux поднимает PostgreSQL и проверяет журнал, права и синхронизацию остатков через gRPC.

Для повторения сценариев с временной PostgreSQL смотрите [локальный прогон](tools/acceptance/README.md).
