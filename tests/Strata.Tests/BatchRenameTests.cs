using System.IO;
using Strata.Shell.Services.Files;
using Xunit;

namespace Strata.Tests;

public sealed class BatchRenameTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("strata-rename-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private List<(string, bool)> Files(params string[] names)
    {
        foreach (string name in names)
            File.WriteAllText(Path.Combine(_folder, name), name); // el contenido dice cuál era
        return names.Select(n => (Path.Combine(_folder, n), false)).ToList();
    }

    private string ContentOf(string name) => File.ReadAllText(Path.Combine(_folder, name));

    [Theory]
    [InlineData("Viaje ##", "Viaje 07.jpg")]
    [InlineData("* (#)", "foto (7).jpg")]
    [InlineData("Viaje", "Viaje 7.jpg")] // sin # ni *: el número va al final
    [InlineData("", "foto.jpg")]
    public void The_pattern_makes_the_name_and_keeps_the_extension(string pattern, string expected) =>
        Assert.Equal(expected, BatchRename.Plan([(@"C:\x\foto.jpg", false)], new() { Pattern = pattern, Start = 7 }, _ => false).Single().NewName);

    [Fact]
    public void Replacing_does_not_touch_the_extension_but_folders_have_none()
    {
        var plan = BatchRename.Plan([(@"C:\x\IMG.img", false), (@"C:\x\img.v2", true), (@"C:\x\.gitignore", false)],
                                    new() { Find = "img", Replace = "a" }, _ => false);
        Assert.Equal(["a.img", "a.v2", ".gitignore"], plan.Select(p => p.NewName));
    }

    [Fact]
    public void Invalid_repeated_and_taken_names_are_marked()
    {
        Assert.NotNull(BatchRename.Plan([(@"C:\x\a.txt", false)], new() { Pattern = "a/#" }, _ => false)[0].Error);
        Assert.NotNull(BatchRename.Plan([(@"C:\x\a.txt", false)], new() { Find = "a", Replace = "" }, _ => false)[0].Error);
        Assert.All(BatchRename.Plan([(@"C:\x\a1.txt", false), (@"C:\x\a2.txt", false)], new() { Find = "1", Replace = "2" }, _ => false),
                   p => Assert.NotNull(p.Error));
        Assert.NotNull(BatchRename.Plan([(@"C:\x\a.txt", false)], new() { Find = "a", Replace = "b" }, _ => true)[0].Error);
    }

    [Fact]
    public void Names_that_move_onto_each_other_do_not_lose_anything_and_can_be_undone()
    {
        var items = Files("1.txt", "2.txt", "3.txt");
        var (done, error) = BatchRename.Apply(BatchRename.Plan(items, new() { Pattern = "#", Start = 2 }));
        Assert.Null(error);
        Assert.Equal(["1.txt", "2.txt", "3.txt"], new[] { "2.txt", "3.txt", "4.txt" }.Select(ContentOf));

        var back = done.Select(d => new BatchRenameItem(d.To, d.IsFolder, Path.GetFileName(d.From), null)).ToList();
        Assert.Null(BatchRename.Apply(back).Error);
        Assert.Equal(["1.txt", "2.txt", "3.txt"], Directory.GetFiles(_folder).Select(Path.GetFileName).Order());
        Assert.Equal("1.txt", ContentOf("1.txt"));
    }

    [Fact]
    public void A_file_in_use_stays_with_its_name_and_the_rest_change()
    {
        var items = Files("a1.txt", "a2.txt");
        using (new FileStream(items[0].Item1, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (done, error) = BatchRename.Apply(BatchRename.Plan(items, new() { Find = "a", Replace = "b" }));
            Assert.NotNull(error);
            Assert.Single(done);
        }
        Assert.Equal(["a1.txt", "b2.txt"], Directory.GetFiles(_folder).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void Only_the_letter_case_can_change()
    {
        var items = Files("nota.txt");
        Assert.Null(BatchRename.Apply(BatchRename.Plan(items, new() { Find = "nota", Replace = "NOTA" })).Error);
        Assert.Equal("NOTA.txt", Path.GetFileName(Directory.GetFiles(_folder).Single()));
    }
}
