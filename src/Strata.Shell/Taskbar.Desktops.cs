using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Strata.Shell.Services;
using Strata.Shell.Services.Localization;

namespace Strata.Shell;

/// <summary>El botón de escritorios virtuales: el número del que se ve; clic para elegir otro, rueda para pasar.</summary>
public partial class Taskbar
{
    private bool _desktopsOn;

    private void ListenDesktops(bool on)
    {
        if (on == _desktopsOn)
            return;
        _desktopsOn = on;
        if (on)
        {
            VirtualDesktops.Subscribe();
            VirtualDesktops.Changed += UpdateDesktops;
            UpdateDesktops();
        }
        else
        {
            VirtualDesktops.Unsubscribe();
            VirtualDesktops.Changed -= UpdateDesktops;
        }
    }

    private void UpdateDesktops()
    {
        var desktops = VirtualDesktops.Current;
        DesktopNumber.Text = (desktops.Current + 1).ToString();
        DesktopsButton.ToolTip = Loc.F("{0} ({1} de {2})", desktops.Names[desktops.Current], desktops.Current + 1, desktops.Names.Count);
    }

    private void DesktopsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = DesktopsButton, Placement = MenuPlacement(Position) };
        var desktops = VirtualDesktops.Current;
        for (int i = 0; i < desktops.Names.Count; i++)
        {
            int index = i;
            var item = Entry(desktops.Names[i].Replace("_", "__"), () => VirtualDesktops.SwitchTo(index));
            item.IsCheckable = true;
            item.IsChecked = i == desktops.Current;
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Entry(Loc.T("Nuevo escritorio"), VirtualDesktops.Create));
        if (desktops.Names.Count > 1)
            menu.Items.Add(Entry(Loc.T("Cerrar este escritorio"), VirtualDesktops.CloseCurrent));
        menu.Items.Add(Entry(Loc.T("Ver todos y mover ventanas"), VirtualDesktops.ShowTaskView));
        menu.IsOpen = true;
    }

    private void DesktopsButton_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        VirtualDesktops.SwitchTo(VirtualDesktops.Current.Current + (e.Delta > 0 ? -1 : 1));
        e.Handled = true;
    }

    private void ClipboardButton_Click(object sender, RoutedEventArgs e) =>
        Flyouts.FlyoutManager.Toggle<Flyouts.ClipboardFlyout>(ClipboardButton);
}
