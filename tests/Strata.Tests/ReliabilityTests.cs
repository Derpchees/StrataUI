using System.Globalization;
using System.Windows.Threading;
using Strata.Shell.Services;
using Xunit;

namespace Strata.Tests;

public class ReliabilityTests
{
    [Fact]
    public void Only_recent_crashes_count_and_the_fourth_one_stays_closed()
    {
        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        string At(int minutes) => now.AddMinutes(-minutes).ToString("O", CultureInfo.InvariantCulture);

        var recent = CrashRestart.Recent([At(60), At(9), At(5), "basura", At(-3)], now);
        Assert.Equal(2, recent.Count);
        Assert.True(CrashRestart.ShouldOpen([.. recent, now]));
        Assert.False(CrashRestart.ShouldOpen([.. recent, now, now]));
    }

    [Fact]
    public void A_slow_task_is_reported_but_one_waiting_in_a_nested_loop_is_not()
    {
        var stalls = new List<string>();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = new UiStalls(dispatcher, (_, what) => stalls.Add(what));
            dispatcher.BeginInvoke(Slow);
            dispatcher.BeginInvoke(() => { });
            dispatcher.BeginInvoke(() =>
            {
                // Como un menú abierto: espera medio segundo, pero sigue atendiendo.
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                timer.Tick += (_, _) => frame.Continue = false;
                timer.Start();
                Dispatcher.PushFrame(frame);
                timer.Stop();
            });
            dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, dispatcher.InvokeShutdown);
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(10_000));
        Assert.Contains(nameof(Slow), Assert.Single(stalls));
    }

    private static void Slow() => Thread.Sleep(UiStalls.Limit + TimeSpan.FromMilliseconds(60));
}
