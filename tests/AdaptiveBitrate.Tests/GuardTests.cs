using AdaptiveBitrate.Core;
using Xunit;

namespace AdaptiveBitrate.Tests;

public class GuardTests
{
    private static ServerLoad Load(int encodes = 0, int slow = 0, bool breaker = false, bool hardware = false, int cores = 8)
        => new(encodes, slow, breaker, hardware, cores);

    [Fact]
    public void AQuietServerGivesTheFullLadder()
    {
        Assert.Equal((Admission.Full, (string?)null), Guard.Admit(new GuardOptions(), Load()));
    }

    [Fact]
    public void TheAutomaticCapFollowsTheCoresWithoutHardwareAndThereIsNoneWithHardware()
    {
        Assert.Equal(1, Guard.AutoMaxEncodes(false, 1));
        Assert.Equal(1, Guard.AutoMaxEncodes(false, 2));
        Assert.Equal(2, Guard.AutoMaxEncodes(false, 4));
        Assert.Equal(3, Guard.AutoMaxEncodes(false, 8));
        Assert.Equal(6, Guard.AutoMaxEncodes(false, 16));
        Assert.Null(Guard.AutoMaxEncodes(true, 4));
        Assert.Equal(1, Guard.AutoMaxEncodes(false, 0));                            // cœurs inconnus : le plus prudent
    }

    [Fact]
    public void AtTheCapTheServerRefusesAndOneSlotBelowItGivesTwoQualities()
    {
        var o = new GuardOptions();                                                // 8 cœurs : plafond automatique de 3
        Assert.Equal(Admission.Full, Guard.Admit(o, Load(encodes: 1)).Admission);
        Assert.Equal(Admission.Reduced, Guard.Admit(o, Load(encodes: 2)).Admission);
        Assert.Equal(Admission.Refused, Guard.Admit(o, Load(encodes: 3)).Admission);
        Assert.Equal(Admission.Refused, Guard.Admit(o, Load(encodes: 7)).Admission);
        // réduction coupée : l'échelle complète jusqu'au plafond
        Assert.Equal(Admission.Full, Guard.Admit(new GuardOptions { Reduce = false }, Load(encodes: 2)).Admission);
        // plafond réglé à la main, même avec une carte graphique
        Assert.Equal(Admission.Refused, Guard.Admit(new GuardOptions { MaxEncodes = 5 }, Load(encodes: 5, hardware: true)).Admission);
        Assert.Equal(Admission.Full, Guard.Admit(new GuardOptions(), Load(encodes: 40, hardware: true)).Admission);
        // plafond de 1 : jamais d'échelle réduite (pas de place pour deux)
        Assert.Equal(Admission.Full, Guard.Admit(new GuardOptions { MaxEncodes = 1 }, Load(encodes: 0)).Admission);
        Assert.Equal(Admission.Refused, Guard.Admit(new GuardOptions { MaxEncodes = 1 }, Load(encodes: 1)).Admission);
    }

    [Fact]
    public void ASlowEncodeOrAnOpenBreakerRefusesWhateverTheCount()
    {
        var o = new GuardOptions();
        Assert.Equal(Admission.Refused, Guard.Admit(o, Load(slow: 1, hardware: true)).Admission);
        Assert.Equal(Admission.Refused, Guard.Admit(o, Load(breaker: true, hardware: true)).Admission);
        Assert.Equal(Admission.Full, Guard.Admit(new GuardOptions { Slow = false, Failures = false }, Load(slow: 1, breaker: true, hardware: true)).Admission);
    }

    [Fact]
    public void EachMeasureCanBeSwitchedOffAndTheMasterSwitchCutsThemAll()
    {
        var full = Load(encodes: 9, slow: 2, breaker: true);
        Assert.Equal(Admission.Refused, Guard.Admit(new GuardOptions(), full).Admission);
        Assert.Equal((Admission.Full, (string?)null), Guard.Admit(new GuardOptions { Enabled = false }, full));
        Assert.Equal(Admission.Full, Guard.Admit(new GuardOptions { Encodes = false, Slow = false, Failures = false }, full).Admission);
    }

    [Fact]
    public void AReducedLadderKeepsOnlyTheLowestAddedQuality()
    {
        Assert.Equal(new[] { 4 }, Guard.Shorten(new[] { 1, 2, 3, 4 }));
        Assert.Equal(new[] { 1 }, Guard.Shorten(new[] { 1 }));
        Assert.Empty(Guard.Shorten(System.Array.Empty<int>()));
    }

    [Fact]
    public void TheBreakerOpensAfterThreeFailuresInFiveMinutesAndClosesTenMinutesAfterTheLast()
    {
        var b = new Breaker();
        b.Fail(0);
        b.Fail(100);
        Assert.False(b.IsOpen(101));
        b.Fail(350);                                                               // le premier est sorti de la fenêtre
        Assert.False(b.IsOpen(351));
        Assert.Equal(2, b.Recent(351));
        b.Fail(380);
        Assert.True(b.IsOpen(381));
        Assert.True(b.IsOpen(979));
        Assert.False(b.IsOpen(981));
    }

    [Fact]
    public void OutOfRangeSettingsAreBounded()
    {
        Assert.Equal(0, new GuardOptions { MaxEncodes = -3 }.Sanitized().MaxEncodes);
        Assert.Equal(64, new GuardOptions { MaxEncodes = 900 }.Sanitized().MaxEncodes);
    }
}
