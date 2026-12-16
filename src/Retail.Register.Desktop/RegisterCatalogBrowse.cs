using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

internal sealed class RegisterCatalogBrowse : Window
{
    internal const int PageSize = 20;
    private readonly Func<int, IReadOnlyList<StockItem>> loadPage;
    private readonly Func<IReadOnlyList<StockItem>> loadRecent;
    private readonly ListBox rows;
    private readonly TextBlock status;
    private readonly Button previous;
    private readonly Button next;
    private readonly Button choose;
    private int page;
    private bool recent;

    private sealed record ProductRow(StockItem Item)
    {
        public override string ToString() => $"{Item.Name}   ·   {Item.Barcode}".Trim(' ', '·');
    }

    internal RegisterCatalogBrowse(Func<int, IReadOnlyList<StockItem>> loadPage, Func<IReadOnlyList<StockItem>> loadRecent)
    {
        this.loadPage = loadPage;
        this.loadRecent = loadRecent;
        Title = "Каталог товаров";
        Width = 590;
        MinWidth = 390;
        Height = 470;
        MinHeight = 365;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetAutomationId(this, "RegisterCatalog");

        status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(status, "RegisterCatalog.Status");
        var menu = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 6 };
        menu.Children.Add(new TextBlock
        {
            Text = "Каталог товаров", Classes = { "screenTitle" }, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        });
        Put(menu, Action("Все товары", "All", () => { recent = false; page = 0; Reload(); }), 1);
        Put(menu, Action("Недавние", "Recent", () => { recent = true; page = 0; Reload(); }), 2);

        rows = new ListBox
        {
            Classes = { "registerRows" },
            ItemTemplate = new FuncDataTemplate<ProductRow>((row, _) => new TextBlock
            {
                Text = row?.ToString(), TextWrapping = TextWrapping.Wrap, MaxLines = 3
            })
        };
        AutomationProperties.SetAutomationId(rows, "RegisterCatalog.List");
        AutomationProperties.SetName(rows, "Товары каталога");
        var pagination = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 7 };
        previous = Action("‹ Назад", "Previous", () => Move(-1));
        next = Action("Дальше ›", "Next", () => Move(1));
        pagination.Children.Add(previous);
        Put(pagination, status, 1);
        Put(pagination, next, 2);

        var actions = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 8 };
        choose = Action("Выбрать товар", "Choose", () => { if (rows.SelectedItem is ProductRow row) Close(row.Item); });
        choose.Classes.Add("primary");
        choose.IsEnabled = false;
        rows.SelectionChanged += (_, _) => choose.IsEnabled = rows.SelectedItem is ProductRow;
        actions.Children.Add(Action("Закрыть", "Close", () => Close(null)));
        Put(actions, choose, 1);

        var view = new Grid { Margin = new Thickness(12), RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 6 };
        view.Children.Add(menu);
        Grid.SetRow(rows, 1); view.Children.Add(rows);
        Grid.SetRow(pagination, 2); view.Children.Add(pagination);
        Grid.SetRow(actions, 3); view.Children.Add(actions);
        Content = new Border { Margin = new Thickness(8), Classes = { "registerShell" }, Child = view };
        Reload();
    }

    private void Move(int step)
    {
        if (recent || step == -1 && !previous.IsEnabled || step == 1 && !next.IsEnabled) return;
        page += step;
        Reload();
    }

    private void Reload()
    {
        try
        {
            var data = recent ? loadRecent() : loadPage(page);
            // The catalog can refresh while the dialog is open. If the last page
            // disappeared, return to a valid page rather than trapping the cashier.
            if (!recent && data.Count == 0 && page > 0) { page = 0; data = loadPage(page); }
            rows.ItemsSource = data.Take(PageSize).Select(item => new ProductRow(item)).ToArray();
            if (rows.Items.Count > 0) rows.ScrollIntoView(0);
            rows.SelectedIndex = -1;
            choose.IsEnabled = false;
            previous.IsEnabled = !recent && page > 0;
            next.IsEnabled = !recent && data.Count > PageSize;
            status.Text = recent ? data.Count == 0 ? "Недавних товаров пока нет." : "Недавние товары"
                : data.Count == 0 ? "Каталог пока пуст." : $"Страница {page + 1}";
        }
        catch (SqliteException)
        {
            rows.ItemsSource = null;
            choose.IsEnabled = previous.IsEnabled = next.IsEnabled = false;
            status.Text = "Не удалось открыть каталог. Попробуйте ещё раз.";
        }
    }

    private static void Put(Grid grid, Control control, int column)
    {
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }

    private static Button Action(string caption, string id, Action action)
    {
        var button = new Button { Content = caption, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetAutomationId(button, "RegisterCatalog." + id);
        button.Click += (_, _) => action();
        return button;
    }
}
