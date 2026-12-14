using System.IO;
using Strata.Shell.Services.StartMenu;

namespace Strata.Tests;

/// <summary>Lo que no es una app no sale en Inicio, y los anclados de apps desinstaladas se quitan.</summary>
public sealed class StartMenuCleanupTests
{
    [Theory]
    [InlineData("iVMS-4200 3.14.0.6 User Manual", @"{6D809377-6AF0-444B-8957-A3773F02200E}\iVMS-4200 Site\Doc\User Manual.pdf")]
    [InlineData("Uninstall Strata UI", @"{6D809377-6AF0-444B-8957-A3773F02200E}\StrataUI\unins000.exe")]
    [InlineData("Torch", @"{6D809377-6AF0-444B-8957-A3773F02200E}\webrec\Torch\5.1.412650.0\uninst.exe")]
    [InlineData("Herramienta", @"{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}\Tool\Tool-Uninstaller.exe")]
    [InlineData("Desinstalar Algo", "Algo.App")]
    [InlineData("Algo Uninstaller", "Algo.App")]
    [InlineData("Readme", @"{6D809377-6AF0-444B-8957-A3773F02200E}\App\readme.txt")]
    [InlineData("App Website", "https://example.com")]
    [InlineData("Release Notes", @"{6D809377-6AF0-444B-8957-A3773F02200E}\App\notes.html")]
    [InlineData("License", @"{6D809377-6AF0-444B-8957-A3773F02200E}\App\license.rtf")]
    [InlineData("Help", @"{6D809377-6AF0-444B-8957-A3773F02200E}\App\app.chm")]
    public void Junk_is_not_an_app(string name, string id) => Assert.True(StartMenuService.IsNoise(name, id));

    [Theory]
    [InlineData("Get Help", "Microsoft.GetHelp_8wekyb3d8bbwe!App")]
    [InlineData("Excel", "Microsoft.Office.EXCEL.EXE.15")]
    [InlineData("Counter-Strike 2", "steam://rungameid/730")]
    [InlineData("CorelDRAW", @"{6D809377-6AF0-444B-8957-A3773F02200E}\Corel\CorelDRAW.exe")]
    [InlineData("Installer Tool", @"{6D809377-6AF0-444B-8957-A3773F02200E}\Tools\installertool.exe")]
    [InlineData("Manual Focus", @"{6D809377-6AF0-444B-8957-A3773F02200E}\MF\mf.exe")]
    [InlineData("Panel de control", "Microsoft.Windows.ControlPanel")]
    public void Real_apps_stay(string name, string id) => Assert.False(StartMenuService.IsNoise(name, id));

    [Theory]
    [InlineData("MsiExec.exe /I{12345678-1234-1234-1234-123456789ABC}", "MsiExec.exe /X{12345678-1234-1234-1234-123456789ABC}")]
    [InlineData("MsiExec.exe /X{12345678-1234-1234-1234-123456789ABC}", "MsiExec.exe /X{12345678-1234-1234-1234-123456789ABC}")]
    [InlineData(@"""C:\Apps\Tool\unins000.exe""", @"""C:\Apps\Tool\unins000.exe""")]
    public void Msi_entries_uninstall_directly(string command, string expected) =>
        Assert.Equal(expected, AppActions.MsiUninstall(command));

    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0);

    [Fact]
    public void An_app_uninstalled_during_the_session_is_unpinned_at_once()
    {
        var seen = new Dictionary<string, string> { ["a"] = "App A", ["b"] = "App B" };
        var current = new Dictionary<string, string> { ["a"] = "App A" };
        var missing = new Dictionary<string, DateTime>();

        var decisions = PinCleanup.Decide(["a", "b"], seen, current, _ => false, missing, Now);

        Assert.Equal(new Dictionary<string, string?> { ["b"] = null }, decisions);
        Assert.Empty(missing);
    }

    [Fact]
    public void A_reinstalled_app_keeps_its_place_under_the_new_id()
    {
        var seen = new Dictionary<string, string> { [@"C:\Users\x\Desktop\Juego.exe"] = "Juego" };
        var current = new Dictionary<string, string> { ["Juego.Id"] = "Juego" };

        var decisions = PinCleanup.Decide([@"C:\Users\x\Desktop\Juego.exe"], seen, current, _ => false,
            new Dictionary<string, DateTime>(), Now);

        Assert.Equal("Juego.Id", decisions[@"C:\Users\x\Desktop\Juego.exe"]);
    }

    [Fact]
    public void A_pin_missing_since_startup_waits_before_being_removed()
    {
        var empty = new Dictionary<string, string>();
        var missing = new Dictionary<string, DateTime>();

        Assert.Empty(PinCleanup.Decide(["gone"], empty, empty, _ => false, missing, Now));
        Assert.Equal(Now, missing["gone"]);
        Assert.Empty(PinCleanup.Decide(["gone"], empty, empty, _ => false, missing, Now + TimeSpan.FromDays(1)));

        var decisions = PinCleanup.Decide(["gone"], empty, empty, _ => false, missing, Now + PinCleanup.Grace);

        Assert.True(decisions.ContainsKey("gone"));
        Assert.Null(decisions["gone"]);
        Assert.Empty(missing);
    }

    [Fact]
    public void A_pin_that_comes_back_or_is_available_is_kept()
    {
        var empty = new Dictionary<string, string>();
        var missing = new Dictionary<string, DateTime> { ["back"] = Now - TimeSpan.FromDays(10), ["unpinned"] = Now };
        var current = new Dictionary<string, string> { ["back"] = "Back" };

        var decisions = PinCleanup.Decide(["back", "file"], empty, current, id => id == "file", missing, Now);

        Assert.Empty(decisions);
        Assert.Empty(missing); // "back" volvió, "file" existe y "unpinned" ya no está anclado
    }

    private const string Local = @"C:\Users\x\AppData\Local";
    private static readonly string[] Roots = [@"C:\Program Files", @"C:\Program Files (x86)", Local];

    [Theory]
    [InlineData(@"C:\Program Files\BraveSoftware\Brave-Browser\Application\chrome_proxy.exe", @"C:\Users\x\AppData\Local\BraveSoftware\Brave-Browser\User Data")]
    [InlineData(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge_proxy.exe", @"C:\Users\x\AppData\Local\Microsoft\Edge\User Data")]
    [InlineData(@"C:\Users\x\AppData\Local\Vivaldi\Application\vivaldi_proxy.exe", @"C:\Users\x\AppData\Local\Vivaldi\User Data")]
    [InlineData(@"C:\Program Files\Google\Chrome\chrome.exe", null)]   // no está en "Application"
    [InlineData(@"D:\Apps\Brave\Application\chrome_proxy.exe", null)]   // fuera de las carpetas conocidas
    [InlineData(null, null)]
    public void Web_app_browser_profile_folder(string? target, string? expected) =>
        Assert.Equal(expected, OrphanWebApps.UserDataFor(target, Local, Roots));

    [Fact]
    public void Web_app_shortcut_is_orphan_only_when_its_profile_lacks_the_app()
    {
        // En una PC real la ruta depende del usuario: se arma con la carpeta de esta.
        var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            @"BraveSoftware\Brave-Browser\Application\chrome_proxy.exe");
        var resources = Path.Combine(OrphanWebApps.UserDataFor(target)!, "Profile 2", "Web Applications", "Manifest Resources");
        const string id = "fkohhjmjdlhkepnibcbniikfhffbpblo";
        const string args = " --profile-directory=\"Profile 2\" --app-id=" + id;

        // El perfil tiene apps, pero no esta: se desinstaló.
        Assert.True(OrphanWebApps.IsOrphan(target, args, p => p == resources));
        // Sigue instalada.
        Assert.False(OrphanWebApps.IsOrphan(target, args, p => p == resources || p == Path.Combine(resources, id)));
        // Sin la carpeta de apps del perfil no se decide nada.
        Assert.False(OrphanWebApps.IsOrphan(target, args, _ => false));
        // No es una app web.
        Assert.False(OrphanWebApps.IsOrphan(target, "--profile-directory=Default", p => p == resources));
    }
}
