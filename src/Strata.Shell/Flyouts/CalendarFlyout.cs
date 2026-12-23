using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Strata.Shell.Services;
using Strata.Shell.Controls;
using Strata.Shell.Services.Calendar;
using Strata.Shell.Services.Localization;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Strata.Shell.Flyouts;

/// <summary>
/// Calendario del reloj, como el de Windows 11: la fecha de hoy arriba y el mes en una cuadrícula
/// propia con los estilos de los paneles (el Calendar de WPF trae el aspecto de Windows 7). Las
/// flechas o la rueda cambian de mes; clic en el mes vuelve a hoy y en un día, sus eventos (de los
/// calendarios agregados, ver <see cref="CalendarFeeds"/>). Abajo, un temporizador.
/// </summary>
public sealed class CalendarFlyout : FlyoutWindow
{
    private readonly TextBlock _month = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly UniformGrid _days = new() { Columns = 7 };
    private readonly StackPanel _events = new() { Margin = new Thickness(4, 4, 0, 0) };
    private readonly StackPanel _countdown = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 0) };
    private readonly System.Windows.Threading.DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private TextBlock? _left;
    private List<CalendarEntry> _entries = [];
    private bool _asking;
    private DateTime _selected = DateTime.Today;
    private DateTime _shown = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    private static CultureInfo Culture => CultureInfo.GetCultureInfo(Loc.Language);

    public CalendarFlyout()
    {
        Title = Loc.T("Calendario");
        Width = 340;
        var content = new StackPanel { Margin = new Thickness(14, 16, 14, 12) };

        var today = new TextBlock { Margin = new Thickness(4, 0, 0, 10), TextWrapping = TextWrapping.Wrap };
        today.SetResourceReference(StyleProperty, "FlyoutTitle");
        string date = DateTime.Today.ToString(Loc.T("dddd d 'de' MMMM"), Culture);
        today.Text = char.ToUpper(date[0], Culture) + date[1..];
        content.Children.Add(today);

        // Mes y flechas
        var header = new Grid { Margin = new Thickness(4, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var month = new System.Windows.Controls.Button { Content = _month, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 4, 6, 4),
                                 ToolTip = Loc.T("Volver a hoy") };
        month.SetResourceReference(StyleProperty, "FlyoutRow");
        _month.SetResourceReference(StyleProperty, "FlyoutText");
        _month.FontWeight = FontWeights.SemiBold;
        month.Click += (_, _) =>
        {
            _selected = DateTime.Today;
            Show(new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1), 0);
        };
        header.Children.Add(month);
        header.Children.Add(Arrow(SymbolRegular.ChevronUp20, Loc.T("Mes anterior"), -1, 1));
        header.Children.Add(Arrow(SymbolRegular.ChevronDown20, Loc.T("Mes siguiente"), 1, 2));
        content.Children.Add(header);

        // Iniciales de los días, empezando por el primero de la semana del idioma
        var names = new UniformGrid { Columns = 7, Margin = new Thickness(0, 0, 0, 2) };
        var first = Culture.DateTimeFormat.FirstDayOfWeek;
        for (int i = 0; i < 7; i++)
        {
            var name = new TextBlock
            {
                Text = Culture.DateTimeFormat.GetShortestDayName((DayOfWeek)(((int)first + i) % 7)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 4),
            };
            name.SetResourceReference(StyleProperty, "FlyoutHint");
            names.Children.Add(name);
        }
        content.Children.Add(names);
        content.Children.Add(_days);
        content.Children.Add(Separator());
        content.Children.Add(_events);
        content.Children.Add(Separator());
        content.Children.Add(_countdown);
        _days.PreviewMouseWheel += (_, e) =>
        {
            Show(_shown.AddMonths(e.Delta > 0 ? -1 : 1), e.Delta > 0 ? -1 : 1);
            e.Handled = true;
        };
        Content = content;
        Show(_shown, 0);

        Countdown.Changed += ShowCountdown;
        _tick.Tick += (_, _) => UpdateLeft();
        Closed += (_, _) =>
        {
            _tick.Stop();
            Countdown.Changed -= ShowCountdown;
        };
        ShowCountdown();
        Loaded += async (_, _) =>
        {
            if (await CalendarFeeds.RefreshAsync())
                await LoadEntriesAsync();
        };
    }

    /// <summary>El cuadro para agregar un calendario le quita el foco: el panel espera.</summary>
    protected override bool StayOpenWhenDeactivated => _asking;

    private static Border Separator()
    {
        var line = new Border { Height = 1, Margin = new Thickness(4, 10, 4, 10) };
        line.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
        return line;
    }

    // ── Eventos ─────────────────────────────────────────────────────────────

    private async Task LoadEntriesAsync()
    {
        var month = _shown;
        var start = FirstShown(month);
        var entries = await CalendarFeeds.EntriesAsync(start, start.AddDays(42));
        if (month != _shown)
            return; // ya se pasó a otro mes
        _entries = entries;
        FillDays();
        ShowEvents();
    }

    private void ShowEvents()
    {
        _events.Children.Clear();
        var header = new DockPanel();
        var add = SmallButton(SymbolRegular.CalendarAdd24, Loc.T("Agregar un calendario"));
        add.Click += (_, _) => _ = AskCalendarAsync();
        DockPanel.SetDock(add, Dock.Right);
        header.Children.Add(add);
        string day = _selected == DateTime.Today ? Loc.T("Hoy") : _selected.ToString(Loc.T("dddd d 'de' MMMM"), Culture);
        var title = Styled(char.ToUpper(day[0], Culture) + day[1..], "FlyoutText");
        title.FontWeight = FontWeights.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        _events.Children.Add(header);

        var entries = _entries.Where(e => e.IsOn(_selected)).ToList();
        foreach (var entry in entries.Take(6))
        {
            var row = new Grid { Margin = new Thickness(0, 4, 6, 2), ToolTip = entry.Place.Length > 0 ? $"{entry.Calendar}\n{entry.Place}" : entry.Calendar };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(Styled(entry.AllDay ? Loc.T("Todo el día") : entry.Start < _selected ? "…" : entry.Start.ToString("t", CultureInfo.CurrentCulture), "FlyoutHint"));
            var name = Styled(entry.Title.Length > 0 ? entry.Title : Loc.T("Sin título"), "FlyoutText");
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            _events.Children.Add(row);
        }
        if (entries.Count > 6)
            _events.Children.Add(Styled(Loc.F("y {0} más", entries.Count - 6), "FlyoutHint"));
        else if (entries.Count == 0)
            _events.Children.Add(Styled(CalendarFeeds.Feeds.Count == 0 ? Loc.T("Agrega un calendario para ver tus eventos.") : Loc.T("Sin eventos"), "FlyoutHint"));
    }

    private async Task AskCalendarAsync()
    {
        _asking = true;
        try
        {
            var url = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 0, 0, 10) };
            var name = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 0, 0, 10) };
            var form = new StackPanel { Children = { Caption(Loc.T("Enlace iCal")), url, Caption(Loc.T("Nombre (opcional)")), name } };
            // Los que ya hay, marcados: lo que se desmarca se quita al aceptar.
            var kept = CalendarFeeds.Feeds.Select(f => (Feed: f, Box: new CheckBox { Content = new TextBlock { Text = f.Name }, IsChecked = true, Margin = new Thickness(0, 2, 0, 0) })).ToList();
            if (kept.Count > 0)
                form.Children.Add(Caption(Loc.T("Tus calendarios (desmarca uno para quitarlo)")));
            foreach (var (_, box) in kept)
                form.Children.Add(box);
            if (await StrataDialog.ShowAsync(null, Loc.T("Agregar un calendario"),
                    Loc.T("En Google Calendar: Configuración, tu calendario, «Dirección secreta en formato iCal». En Outlook: Calendarios compartidos, Publicar, enlace ICS. Con ese enlace se puede leer tu calendario: se guarda cifrado en este equipo."),
                    form, false, 480, Loc.T("Guardar"), Loc.T("Cancelar")) != 0)
                return;
            foreach (var (feed, box) in kept)
                if (box.IsChecked != true)
                    CalendarFeeds.Remove(feed);
            if (url.Text.Trim().Length > 0 && await CalendarFeeds.AddAsync(name.Text, url.Text) is { } error)
                await StrataDialog.ShowAsync(null, Loc.T("No se agregó el calendario"), error, Loc.T("Aceptar"));
            if (IsVisible)
                await LoadEntriesAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Calendario: no se pudo agregar", ex);
        }
        finally
        {
            _asking = false;
            if (IsVisible)
                Activate();
        }
    }

    private static TextBlock Caption(string text)
    {
        var caption = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return caption;
    }

    private static TextBlock Styled(string text, string style)
    {
        var block = new TextBlock { Text = text };
        block.SetResourceReference(StyleProperty, style);
        return block;
    }

    private static System.Windows.Controls.Button SmallButton(SymbolRegular icon, string tip)
    {
        var button = new System.Windows.Controls.Button { Width = 32, Height = 32, Padding = new Thickness(0), ToolTip = tip, Content = new SymbolIcon { Symbol = icon, FontSize = 15 } };
        button.SetResourceReference(StyleProperty, "FlyoutIconButton");
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
        return button;
    }

    // ── Temporizador ────────────────────────────────────────────────────────

    private void ShowCountdown()
    {
        _countdown.Children.Clear();
        _countdown.Children.Add(new SymbolIcon { Symbol = SymbolRegular.Timer24, FontSize = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        _left = null;
        if (Countdown.End is null)
        {
            _tick.Stop();
            foreach (int minutes in new[] { 1, 5, 10, 25, 60 })
            {
                var button = new System.Windows.Controls.Button { Content = Styled(Loc.F("{0} min", minutes), "FlyoutText"), Padding = new Thickness(7, 5, 7, 5), ToolTip = Loc.T("Empezar un temporizador") };
                button.SetResourceReference(StyleProperty, "FlyoutRow");
                button.Click += (_, _) => Countdown.Start(TimeSpan.FromMinutes(minutes));
                _countdown.Children.Add(button);
            }
            return;
        }
        _left = Styled("", "FlyoutText");
        _left.FontWeight = FontWeights.SemiBold;
        _left.FontSize = 16;
        _left.MinWidth = 70;
        _left.VerticalAlignment = VerticalAlignment.Center;
        _countdown.Children.Add(_left);
        var cancel = SmallButton(SymbolRegular.Dismiss24, Loc.T("Cancelar el temporizador"));
        cancel.Click += (_, _) => Countdown.Cancel();
        _countdown.Children.Add(cancel);
        UpdateLeft();
        _tick.Start();
    }

    private void UpdateLeft()
    {
        if (_left != null)
            _left.Text = Countdown.Format(Countdown.Left);
    }

    private System.Windows.Controls.Button Arrow(SymbolRegular icon, string tip, int months, int column)
    {
        var button = new System.Windows.Controls.Button
        {
            Width = 34, Height = 34, Padding = new Thickness(0), ToolTip = tip,
            Content = new SymbolIcon { Symbol = icon, FontSize = 14 },
        };
        button.SetResourceReference(StyleProperty, "FlyoutIconButton");
        button.Click += (_, _) => Show(_shown.AddMonths(months), months);
        Grid.SetColumn(button, column);
        return button;
    }

    /// <summary>Dibuja el mes; <paramref name="direction"/> anima la entrada desde arriba (-1) o abajo (1).</summary>
    private void Show(DateTime month, int direction)
    {
        _shown = month;
        string title = month.ToString("Y", Culture);
        _month.Text = char.ToUpper(title[0], Culture) + title[1..];

        FillDays();
        ShowEvents();
        _ = LoadEntriesAsync();

        if (direction != 0)
            Services.Themes.Motion.In(_days, _days, direction < 0 ? TaskbarPosition.Top : TaskbarPosition.Bottom, 0.6);
    }

    /// <summary>El primer día de la cuadrícula: el comienzo de la semana del día 1.</summary>
    private static DateTime FirstShown(DateTime month) =>
        month.AddDays(-(((int)month.DayOfWeek - (int)Culture.DateTimeFormat.FirstDayOfWeek + 7) % 7));

    private void FillDays()
    {
        _days.Children.Clear();
        var start = FirstShown(_shown);
        for (int i = 0; i < 42; i++)
            _days.Children.Add(Day(start.AddDays(i), _shown));
    }

    private FrameworkElement Day(DateTime day, DateTime month)
    {
        bool today = day == DateTime.Today;
        var cell = new Grid { Width = 38, Height = 38, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 1) };
        if (today)
        {
            var circle = new Ellipse();
            circle.SetResourceReference(Shape.FillProperty, "StrataAccentBrush");
            cell.Children.Add(circle);
        }
        var number = new TextBlock
        {
            Text = day.Day.ToString(),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = today ? FontWeights.SemiBold : FontWeights.Normal,
            // Los días del mes anterior y el siguiente, tenues.
            Opacity = day.Month == month.Month ? 1 : 0.4,
        };
        number.SetResourceReference(StyleProperty, "FlyoutText");
        if (today)
            number.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
        cell.Children.Add(number);
        // El elegido, con un borde; los que tienen algo, con un punto debajo del número.
        if (day == _selected && !today)
        {
            var ring = new Ellipse { StrokeThickness = 1.5 };
            ring.SetResourceReference(Shape.StrokeProperty, "StrataAccentBrush");
            cell.Children.Add(ring);
        }
        if (_entries.Any(e => e.IsOn(day)))
        {
            var dot = new Ellipse { Width = 4, Height = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5) };
            dot.SetResourceReference(Shape.FillProperty, today ? "TextOnAccentFillColorPrimaryBrush" : "StrataAccentBrush");
            cell.Children.Add(dot);
        }
        cell.Background = Brushes.Transparent; // que todo el cuadro reciba el clic
        cell.MouseLeftButtonUp += (_, _) =>
        {
            _selected = day;
            FillDays();
            ShowEvents();
        };
        return cell;
    }
}
