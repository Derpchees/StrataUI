using System.IO;
using System.Windows;
using Strata.Shell.Services.Clipboards;
using Xunit;

namespace Strata.Tests;

public class ClipboardTests
{
    private static ClipItem Text(string text) => new() { Text = text };

    [Fact]
    public void Copying_the_same_again_moves_it_up_and_keeps_it_pinned()
    {
        var list = new ClipList();
        var first = Text("a");
        list.Add(first);
        first.Pinned = true;
        list.Add(Text("b"));
        list.Add(Text("a"));
        Assert.Equal(["a", "b"], list.Items.Select(i => i.Text));
        Assert.True(list.Items[0].Pinned);
    }

    [Fact]
    public void The_oldest_leave_when_full_but_pinned_ones_stay()
    {
        var list = new ClipList();
        var pinned = Text("fijo");
        list.Add(pinned);
        pinned.Pinned = true;
        for (int i = 0; i < ClipList.MaxItems + 10; i++)
            list.Add(Text("n" + i));
        Assert.Equal(ClipList.MaxItems + 1, list.Items.Count);
        Assert.Contains(pinned, list.Items);
        Assert.DoesNotContain(list.Items, i => i.Text == "n0");
        list.Clear();
        Assert.Same(pinned, Assert.Single(list.Items));
    }

    [Fact]
    public void Search_looks_in_text_and_file_names_and_shows_pinned_first()
    {
        var list = new ClipList();
        var old = Text("Factura 12");
        list.Add(old);
        old.Pinned = true;
        list.Add(new ClipItem { Files = [@"C:\x\factura.pdf"] });
        list.Add(Text("otra cosa"));
        var shown = list.Shown(" FACTURA ");
        Assert.Equal(2, shown.Count);
        Assert.Same(old, shown[0]);
    }

    [Fact]
    public void What_an_app_marks_as_private_is_never_kept() => OnSta(() =>
    {
        DataObject With(string? format, object? value)
        {
            var data = new DataObject();
            data.SetText("secreto");
            if (format != null)
                data.SetData(format, value!);
            return data;
        }
        Assert.Equal("secreto", ClipboardHistory.Read(With(null, null))?.Text);
        Assert.Null(ClipboardHistory.Read(With("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([0]))));
        Assert.Null(ClipboardHistory.Read(With("Clipboard Viewer Ignore", new MemoryStream([0]))));
        Assert.Null(ClipboardHistory.Read(With("CanIncludeInClipboardHistory", new MemoryStream([0, 0, 0, 0]))));
        Assert.NotNull(ClipboardHistory.Read(With("CanIncludeInClipboardHistory", new MemoryStream([1, 0, 0, 0]))));
        Assert.Null(ClipboardHistory.Read(With("CanIncludeInClipboardHistory", "raro"))); // ante la duda, no
    });

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null)
            throw new InvalidOperationException(error.Message, error);
    }
}
