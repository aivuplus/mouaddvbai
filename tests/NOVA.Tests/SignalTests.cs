using NOVA.DVB;
using Xunit;

namespace NOVA.Tests;

/// <summary>Combining the signal statistics nodes of a BDA tuner (strength and quality).</summary>
public class SignalTests
{
    [Fact]
    public void A_measured_value_wins_over_a_node_that_answers_zero() => Assert.Equal(72, BdaTuner.Pick([0, 72]));

    [Fact]
    public void Highest_of_several_measured_values() => Assert.Equal(80, BdaTuner.Pick([64, 80, 0]));

    [Fact]
    public void Negative_strength_in_driver_units_is_kept() => Assert.Equal(-45000, BdaTuner.Pick([0, -45000, -52000]));

    [Fact]
    public void Zero_when_every_node_says_zero_and_null_when_none_answered()
    {
        Assert.Equal(0, BdaTuner.Pick([0, 0]));
        Assert.Null(BdaTuner.Pick([]));
    }
}
