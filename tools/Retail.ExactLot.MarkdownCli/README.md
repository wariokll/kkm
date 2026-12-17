# Учебная уценка конкретной партии

Этот инструмент запускается **отдельно от учебной кассы**, только на одноразовом локальном стенде `Retail.ExactLot.FixtureHost`. Он не меняет цены всего товара и не подключается к рабочему серверу. Кассовому приложению переменные из этого терминала не передавайте.

В терминале CLI задайте `RETAIL_EXACT_LOT_ADMIN_ENDPOINT` (`http://127.0.0.1:<порт>`), `RETAIL_EXACT_LOT_ADMIN_TOKEN` (отдельный краткоживущий админ-ключ стенда) и поля `RETAIL_EXACT_LOT_ADMIN_WAREHOUSE`, `RETAIL_EXACT_LOT_ADMIN_REGISTER`, `RETAIL_EXACT_LOT_ADMIN_CASHIER`, `RETAIL_EXACT_LOT_ADMIN_PRODUCT`, `RETAIL_EXACT_LOT_ADMIN_PRICE_TYPE` из настроек учебного склада. Код сначала сверяет все реквизиты с админ-capability стенда. Кассирский ключ не подходит.

```sh
dotnet run --project tools/Retail.ExactLot.MarkdownCli -- --fixture targets
dotnet run --project tools/Retail.ExactLot.MarkdownCli -- --fixture apply "$operation_uuid" 2 850 "$standard_price_id" "$standard_vat_rate_id" 'Тестовая ручная уценка'
dotnet run --project tools/Retail.ExactLot.MarkdownCli -- --fixture cancel "$cancel_uuid" 2 "$markdown_uuid" 'Тестовое снятие уценки'
```

Сумма `850` означает 8,50 ₽ с НДС за единицу. Сначала сверяйте нужную партию и текущую цену в `targets`. Передайте UUID текущей стандартной цены и ставки НДС этой строки: если они изменились, стенд отклонит установку уценки. Сохраните UUID операции до отправки. Если ответ потерялся, повторите тот же UUID и те же поля. Для преднамеренно новой операции создайте новый UUID. При успешной установке `markdown_id` берётся из JSON-ответа; ни ключ, ни причина в нём не выводятся. Перед началом учебного перевода касса заново проверяет серверный расчёт. Уже начатый перевод не переоценивается.
