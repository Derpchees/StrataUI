using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Strata.Shell.Services;
using Strata.Shell.Services.Clipboards;
using Strata.Shell.Services.Localization;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Strata.Shell.Flyouts;

/// <summary>Historial del portapapeles: clic en algo lo vuelve a copiar; se busca, se fija y se borra.</summary>
public sealed class ClipboardFlyout : FlyoutWindow
{
    private readonly Wpf.Ui.Controls.TextBox _search = new() { PlaceholderText = Loc.T("Buscar en lo copiado"), Margin = new Thickness(4, 0, 4, 8) };
    private readonly StackPanel _list = new();
    private readonly TextBlock _empty = Text("", "FlyoutHint");

    public ClipboardFlyout()
    {
        Title = Loc.T("Portapapeles");
        Width = 380;

        var header = new DockPanel { Margin = new Thickness(4, 0, 0, 10) };
        var clear = IconButton(SymbolRegular.Delete24, Loc.T("Borrar todo menos lo fijado"), ClipboardHistory.Clear);
        DockPanel.SetDock(clear, Dock.Right);
        header.Children.Add(clear);
        var title = Text(Loc.T("Portapapeles"), "FlyoutTitle");
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);

        _empty.TextWrapping = TextWrapping.Wrap;
        _empty.Margin = new Thickness(6, 12, 6, 16);
        Content = new StackPanel
        {
            Margin = new Thickness(14, 16, 14, 12),
            Children =
            {
                header, _search, _empty,
                new ScrollViewer { Content = _list, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false },
            },
        };
        _search.TextChanged += (_, _) => Refresh();
        ClipboardHistory.Changed += Refresh;
        Closed += (_, _) => ClipboardHistory.Changed -= Refresh;
        Loaded += (_, _) => _search.Focus();
        Refresh();
    }

    protected override bool HandleEscape()
    {
        if (_search.Text.Length == 0)
            return false;
        _search.Text = "";
        return true;
    }

    private void Refresh()
    {
        var shown = ClipboardHistory.List.Shown(_search.Text);
        _list.Children.Clear();
        foreach (var item in shown)
            _list.Children.Add(Row(item));
        _empty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Text = _search.Text.Length > 0 ? Loc.T("Nada de lo copiado tiene ese texto.")
            : Loc.T("Lo que copies aparecerá aquí. Las contraseñas que tu administrador marca como privadas no se guardan.");
    }

    private Grid Row(ClipItem item)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var copy = new Button { Content = Preview(item), HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 7, 8, 7), ToolTip = Loc.T("Copiar otra vez") };
        copy.SetResourceReference(StyleProperty, "FlyoutRow");
        AutomationProperties.SetName(copy, Describe(item));
        copy.Click += (_, _) =>
        {
            if (ClipboardHistory.Copy(item))
                CloseFlyout();
        };
        row.Children.Add(copy);
        Add(1, IconButton(item.Pinned ? SymbolRegular.PinOff24 : SymbolRegular.Pin24,
                          item.Pinned ? Loc.T("Dejar de fijar") : Loc.T("Fijar"), () => ClipboardHistory.TogglePin(item)));
        Add(2, IconButton(SymbolRegular.Dismiss24, Loc.T("Borrar"), () => ClipboardHistory.Remove(item)));
        return row;

        void Add(int column, Button button)
        {
            Grid.SetColumn(button, column);
            row.Children.Add(button);
        }
    }

    private static string Describe(ClipItem item) =>
        item.Text is { } text ? text.Trim()[..Math.Min(200, text.Trim().Length)]
        : item.Files is { } files ? string.Join(", ", files.Select(FileName))
        : Loc.F("Imagen de {0} × {1}", item.Image!.PixelWidth, item.Image.PixelHeight);

    private static string FileName(string path) => Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : path;

    private static FrameworkElement Preview(ClipItem item)
    {
        if (item.Image is { } image)
            return new System.Windows.Controls.Image { Source = image, MaxHeight = 90, MaxWidth = 250, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
        // Solo el principio: medir un texto enorme para mostrar tres líneas traba el panel.
        var text = Text(Describe(item), "FlyoutText");
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.MaxHeight = 56;
        if (item.Files is null)
            return text;
        var files = new StackPanel { Orientation = Orientation.Horizontal };
        files.Children.Add(new SymbolIcon { Symbol = SymbolRegular.Document24, FontSize = 16, Margin = new Thickness(0, 0, 8, 0) });
        text.MaxWidth = 220;
        files.Children.Add(text);
        return files;
    }

    private static TextBlock Text(string text, string style)
    {
        var block = new TextBlock { Text = text };
        block.SetResourceReference(StyleProperty, style);
        return block;
    }

    private static Button IconButton(SymbolRegular icon, string tip, Action action)
    {
        var button = new Button { Width = 32, Height = 32, Padding = new Thickness(0), ToolTip = tip, VerticalAlignment = VerticalAlignment.Center, Content = new SymbolIcon { Symbol = icon, FontSize = 15 } };
        button.SetResourceReference(StyleProperty, "FlyoutIconButton");
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => action();
        return button;
    }
}
