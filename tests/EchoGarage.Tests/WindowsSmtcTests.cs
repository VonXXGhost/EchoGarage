using EchoGarage.Core.Models;
using EchoGarage.Infrastructure.Windows;

namespace EchoGarage.Tests;

public sealed class WindowsSmtcTests
{
    [Fact]
    public void AttachWindow_ZeroHandle_DoesNotThrow()
    {
        using var smtc = new WindowsSmtcService();
        smtc.AttachWindow(0);
    }

    [Fact]
    public void UpdateMethods_BeforeAttach_DoNotThrow()
    {
        using var smtc = new WindowsSmtcService();
        smtc.UpdatePlaybackState(AudioPlaybackState.Playing, canPlay: true, canPause: true, canNext: true, canPrevious: true);
        smtc.UpdateMetadata("Demo Track 01", "Demo Artist", "Demo Album A", null);
        smtc.ClearMetadata();
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimesAndSubsequentCallsAreSafe()
    {
        var smtc = new WindowsSmtcService();
        smtc.Dispose();
        smtc.Dispose();

        smtc.AttachWindow(0);
        smtc.UpdatePlaybackState(AudioPlaybackState.Stopped, false, false, false, false);
        smtc.UpdateMetadata("Demo Track 01", "Demo Artist", "Demo Album A", null);
        smtc.ClearMetadata();
    }
}
