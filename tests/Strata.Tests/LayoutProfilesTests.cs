using Strata.Shell.Services;
using Xunit;

namespace Strata.Tests;

public class LayoutProfilesTests
{
    private const string Laptop = "DISPLAY#BOE&UID1", Office = "DISPLAY#GSM&UID2";
    private const string D1 = @"\\.\DISPLAY1", D2 = @"\\.\DISPLAY2";

    private static void Bar(StrataSettings s, string device, params BarItem[] items) =>
        s.Layouts[device] = new ScreenLayout { Bars = [new BarConfig { Edge = TaskbarPosition.Bottom, Items = [.. items] }] };

    private static StrataSettings Start(bool enabled)
    {
        var s = new StrataSettings { LayoutPerMonitorSet = enabled };
        Bar(s, D1, BarItem.Start, BarItem.Apps, BarItem.Clock);
        s.Widgets.Add(new WidgetConfig { Id = "reloj", Device = D1 });
        LayoutProfiles.Reconcile(s, [(D1, Laptop)]);
        return s;
    }

    [Fact]
    public void Each_group_of_monitors_gets_back_its_own_bars_and_widgets()
    {
        var s = Start(enabled: true);

        // En la oficina la laptop pasa a ser DISPLAY2: la primera vez sigue igual y luego se cambia.
        Assert.False(LayoutProfiles.Reconcile(s, [(D1, Office), (D2, Laptop)]).Switched);
        Assert.Contains(BarItem.Clock, s.Layouts[D2].Bars[0].Items);
        Bar(s, D1, BarItem.Start, BarItem.Tray);
        Bar(s, D2, BarItem.Apps);
        s.Widgets.Clear();
        s.Widgets.Add(new WidgetConfig { Id = "cpu", Device = D1 });

        // Sola otra vez: vuelve la barra completa y su widget.
        Assert.True(LayoutProfiles.Reconcile(s, [(D1, Laptop)]).Switched);
        Assert.Equal([BarItem.Start, BarItem.Apps, BarItem.Clock], s.Layouts[D1].Bars[0].Items);
        Assert.Equal(("reloj", D1), s.Widgets.Select(w => (w.Id, w.Device!)).Single());

        // Y de vuelta en la oficina, aunque Windows reparta los nombres al revés.
        Assert.True(LayoutProfiles.Reconcile(s, [(D1, Laptop), (D2, Office)]).Switched);
        Assert.Equal([BarItem.Apps], s.Layouts[D1].Bars[0].Items);
        Assert.Equal([BarItem.Start, BarItem.Tray], s.Layouts[D2].Bars[0].Items);
        Assert.Equal(("cpu", D2), s.Widgets.Select(w => (w.Id, w.Device!)).Single());
    }

    [Fact]
    public void Turned_off_it_works_as_before_and_the_profiles_survive_saving()
    {
        var off = Start(enabled: false);
        LayoutProfiles.Reconcile(off, [(D1, Office), (D2, Laptop)]);
        Bar(off, D2, BarItem.Apps);
        Assert.False(LayoutProfiles.Reconcile(off, [(D1, Laptop)]).Switched);
        Assert.Equal([BarItem.Apps], off.Layouts[D1].Bars[0].Items); // lo de la laptop es uno solo
        Assert.Empty(off.LayoutProfiles);

        var on = Start(enabled: true);
        LayoutProfiles.Reconcile(on, [(D1, Office), (D2, Laptop)]);
        var read = Settings.Deserialize(Settings.Serialize(on));
        Assert.True(LayoutProfiles.Reconcile(read, [(D1, Laptop)]).Switched);
    }

    [Fact]
    public void Virtual_desktops_are_read_with_their_names_and_the_current_one()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var list = VirtualDesktops.Parse([.. a.ToByteArray(), .. b.ToByteArray()], b.ToByteArray(), id => id == b ? "Trabajo" : null);
        Assert.Equal(1, list.Current);
        Assert.Equal(2, list.Names.Count);
        Assert.Equal("Trabajo", list.Names[1]);
        Assert.Contains("1", list.Names[0]);
        Assert.Equal((1, 0), (VirtualDesktops.Parse(null, null, _ => null).Names.Count, VirtualDesktops.Parse([1, 2], [3], _ => null).Current));
    }
}
