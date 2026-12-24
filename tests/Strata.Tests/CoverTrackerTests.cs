using Strata.Shell.Services.Media;
using Xunit;

namespace Strata.Tests;

public class CoverTrackerTests
{
    private static CoverTracker Playing(string song, string hash)
    {
        var covers = new CoverTracker();
        covers.Finish(covers.Begin(song).Read, song, hash);
        return covers;
    }

    [Fact]
    public void The_right_cover_arriving_after_the_title_replaces_the_previous_one()
    {
        var covers = Playing("uno", "A");
        var (read, newSong) = covers.Begin("dos");
        Assert.True(newSong);
        Assert.False(covers.Finish(read, "dos", "A")); // la app todavía entrega la anterior
        Assert.True(covers.Doubtful);

        (read, newSong) = covers.Begin("dos"); // el segundo aviso, con la misma canción
        Assert.False(newSong);
        Assert.True(covers.Finish(read, "dos", "B"));
        Assert.Equal("B", covers.Hash);
        Assert.False(covers.Doubtful);
    }

    [Fact]
    public void A_slow_read_of_the_previous_song_does_not_replace_the_new_cover()
    {
        var covers = Playing("uno", "A");
        int slow = covers.Begin("dos").Read, fast = covers.Begin("tres").Read;
        Assert.True(covers.Finish(fast, "tres", "C"));
        Assert.False(covers.Finish(slow, "dos", "B"));
        Assert.Equal("C", covers.Hash);

        // Dos lecturas de la misma canción que terminan al revés: vale la que empezó después.
        int first = covers.Begin("tres").Read, second = covers.Begin("tres").Read;
        Assert.True(covers.Finish(second, "tres", "C2"));
        Assert.False(covers.Finish(first, "tres", "C"));
        Assert.Equal("C2", covers.Hash);
    }

    [Fact]
    public void Songs_of_the_same_album_keep_the_cover_and_one_without_image_clears_it()
    {
        var covers = Playing("uno", "A");
        Assert.False(covers.Finish(covers.Begin("dos").Read, "dos", "A"));
        Assert.Equal("A", covers.Hash);
        Assert.True(covers.Finish(covers.Begin("tres").Read, "tres", null));
        Assert.Null(covers.Hash);
        Assert.True(covers.Doubtful);

        // Con la buena ya puesta, una lectura que falla no la borra.
        Assert.True(covers.Finish(covers.Begin("tres").Read, "tres", "C"));
        Assert.False(covers.Finish(covers.Begin("tres").Read, "tres", null));
        Assert.Equal("C", covers.Hash);
    }

    [Fact]
    public void After_everything_stops_a_late_read_is_ignored()
    {
        var covers = Playing("uno", "A");
        int late = covers.Begin("dos").Read;
        covers.Reset();
        Assert.False(covers.Finish(late, "dos", "B"));
        Assert.True(covers.Finish(covers.Begin("dos").Read, "dos", "B"));
    }
}
