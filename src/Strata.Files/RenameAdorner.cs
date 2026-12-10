using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Strata.Shell.Files;

/// <summary>
/// El cuadro para cambiar el nombre, dibujado sobre la lista y no dentro de la celda:
/// así un nombre largo se ve completo (crece hacia la derecha y luego en varias líneas)
/// en vez de quedar recortado por el ancho de la columna o del mosaico.
/// </summary>
internal sealed class RenameAdorner : Adorner
{
    private const double Gap = 8;
    private readonly TextBox _box;
    private readonly bool _wraps;

    /// <param name="target">El contenedor del nombre (el cuadro se alinea con él).</param>
    /// <param name="wraps">Vistas de íconos: mismo ancho que el mosaico, crece hacia abajo.
    /// Si no, crece hacia la derecha hasta el borde visible y después hacia abajo.</param>
    public RenameAdorner(FrameworkElement target, TextBox box, bool wraps) : base(target)
    {
        _box = box;
        _wraps = wraps;
        box.TextWrapping = TextWrapping.Wrap;
        AddVisualChild(box);
        AddLogicalChild(box);
    }

    public TextBox Box => _box;

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _box;

    private double AvailableWidth()
    {
        var target = (FrameworkElement)AdornedElement;
        if (_wraps)
            return target.ActualWidth + 2 * Gap;
        // Hasta el borde derecho de la parte visible de la lista.
        if (FindScrollViewer(target) is { } scroll && scroll.ViewportWidth > 0)
        {
            double left = target.TranslatePoint(new Point(0, 0), scroll).X;
            return Math.Max(target.ActualWidth, scroll.ViewportWidth - left - Gap);
        }
        return target.ActualWidth;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject node)
    {
        while (node != null && node is not ScrollViewer)
            node = VisualTreeHelper.GetParent(node);
        return node as ScrollViewer;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        double max = AvailableWidth();
        double min = Math.Min(max, ((FrameworkElement)AdornedElement).ActualWidth);
        _box.MinWidth = min;
        _box.MaxWidth = max;
        _box.Measure(new Size(max, double.PositiveInfinity));
        return _box.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var target = (FrameworkElement)AdornedElement;
        var size = _box.DesiredSize;
        double x = _wraps ? (target.ActualWidth - size.Width) / 2 : 0;
        // Una sola línea: centrado en la fila, como antes; más líneas: desde arriba.
        double y = _wraps ? 0 : Math.Min(0, (target.ActualHeight - size.Height) / 2);
        _box.Arrange(new Rect(new Point(x, y), size));
        return finalSize;
    }
}
