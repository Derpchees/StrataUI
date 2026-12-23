using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Strata.Shell.Controls;
using Strata.Shell.Services.Files;
using Strata.Shell.Services.Localization;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace Strata.Shell.Files;

/// <summary>Cambiar el nombre de varios a la vez, con la vista previa de cómo queda cada uno.</summary>
internal static class BatchRenameDialog
{
    private const int Previewed = 200;

    /// <summary>Lo que hay que renombrar, o null si se canceló.</summary>
    public static async Task<IReadOnlyList<BatchRenameItem>?> AskAsync(Window? owner, IReadOnlyList<(string Path, bool IsFolder)> items)
    {
        var mode = new ComboBox { ItemsSource = new[] { Loc.T("Nombre nuevo con número"), Loc.T("Buscar y reemplazar") }, SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 12) };
        var pattern = new TextBox { Text = "* #", Margin = new Thickness(0, 0, 8, 4) };
        var start = new TextBox { Text = "1", Width = 80, Margin = new Thickness(0, 0, 0, 4) };
        var find = new TextBox { Margin = new Thickness(0, 0, 0, 8) };
        var replace = new TextBox { Margin = new Thickness(0, 0, 0, 12) };

        // El nombre va primero también en el árbol: el cuadro le da el foco al primer campo.
        var patternRow = new Grid();
        patternRow.ColumnDefinitions.Add(new ColumnDefinition());
        patternRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        patternRow.Children.Add(Field(Loc.T("Nombre"), pattern));
        var startPanel = Field(Loc.T("Empezar en"), start);
        Grid.SetColumn(startPanel, 1);
        patternRow.Children.Add(startPanel);
        var numbered = new StackPanel { Children = { patternRow, Hint(Loc.T("# es el número (## para 01, 02…) y * es el nombre que ya tiene.")) } };
        var replacing = new StackPanel { Children = { Field(Loc.T("Buscar"), find), Field(Loc.T("Reemplazar con"), replace) }, Visibility = Visibility.Collapsed };

        var preview = new ItemsControl();
        var status = Hint("");
        var form = new StackPanel
        {
            Children =
            {
                mode, numbered, replacing,
                new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 6, 4, 6),
                    Background = Brush("SubtleFillColorSecondaryBrush"),
                    Child = new ScrollViewer { MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = preview },
                },
                status,
            },
        };

        List<BatchRenameItem> plan = [];
        void Update()
        {
            bool byNumber = mode.SelectedIndex == 0;
            numbered.Visibility = byNumber ? Visibility.Visible : Visibility.Collapsed;
            replacing.Visibility = byNumber ? Visibility.Collapsed : Visibility.Visible;
            int first = int.TryParse(start.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 1;
            plan = BatchRename.Plan(items, byNumber ? new BatchRenameRule { Pattern = pattern.Text, Start = first }
                                                    : new BatchRenameRule { Find = find.Text, Replace = replace.Text });
            preview.ItemsSource = plan.Take(Previewed).Select(Row).ToList();
            int errors = plan.Count(p => p.Error != null), changes = plan.Count(p => p.Error is null && p.Changes);
            status.Text = errors > 0 ? Loc.F("{0} no se pueden cambiar y quedarán igual; cambian {1} de {2}.", errors, changes, plan.Count)
                                     : Loc.F("Cambian {0} de {1}.", changes, plan.Count);
            status.Foreground = Brush(errors > 0 ? "SystemFillColorCautionBrush" : "TextFillColorTertiaryBrush");
        }
        mode.SelectionChanged += (_, _) => Update();
        foreach (var box in new[] { pattern, start, find, replace })
            box.TextChanged += (_, _) => Update();
        Update();

        int choice = await StrataDialog.ShowAsync(owner, Loc.F("Cambiar el nombre de {0} elementos", items.Count),
                                                  Loc.T("La extensión de los archivos no cambia. Se puede deshacer con Ctrl+Z."),
                                                  form, false, 560, Loc.T("Cambiar nombre"), Loc.T("Cancelar"));
        return choice == 0 && plan.Any(p => p.Error is null && p.Changes) ? plan : null;
    }

    private static StackPanel Field(string caption, UIElement input) => new()
    {
        Children = { new TextBlock { Text = caption, FontSize = 12, Margin = new Thickness(0, 0, 0, 4), Foreground = Brush("TextFillColorSecondaryBrush") }, input },
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 12),
        Foreground = Brush("TextFillColorTertiaryBrush"),
    };

    private static Grid Row(BatchRenameItem item)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        void Cell(int column, string text, string brush, string? tip = null)
        {
            var cell = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = tip ?? text, Foreground = Brush(brush) };
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }
        Cell(0, item.OldName, "TextFillColorSecondaryBrush");
        Cell(1, "→", "TextFillColorTertiaryBrush");
        Cell(2, item.Error is null ? item.NewName : $"{item.NewName} · {item.Error}",
             item.Error != null ? "SystemFillColorCautionBrush" : item.Changes ? "TextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
        return row;
    }

    private static System.Windows.Media.Brush Brush(string key) => (System.Windows.Media.Brush)Application.Current.FindResource(key);
}
