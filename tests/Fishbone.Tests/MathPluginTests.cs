using Fishbone.Plugins.Math;

namespace Fishbone.Tests;

public class MathPluginTests
{
    private static double Eval(string expression) =>
        Convert.ToDouble(FishboneProgram.Run($"let v = {expression};", new FishboneConfiguration().AddPlugin(new MathPlugin())).GetValue("v"));

    [Theory]
    [InlineData("sin(PI / 2)", 1)]
    [InlineData("cos(0)", 1)]
    [InlineData("tan(PI / 4)", 1)]
    [InlineData("asin(1)", Math.PI / 2)]
    [InlineData("acos(1)", 0)]
    [InlineData("atan(1)", Math.PI / 4)]
    [InlineData("atan2(1, -1)", 3 * Math.PI / 4)]
    [InlineData("radians(180)", Math.PI)]
    [InlineData("degrees(PI / 2)", 90)]
    [InlineData("degrees(radians(-37.5))", -37.5)]
    [InlineData("exp(1)", Math.E)]
    [InlineData("log(E)", 1)]
    [InlineData("log10(1000)", 3)]
    [InlineData("floor(-2.5)", -3)]
    [InlineData("ceil(-2.5)", -2)]
    [InlineData("sign(-4)", -1)]
    [InlineData("clamp(12, 0, 10)", 10)]
    [InlineData("clamp(-1, 0, 10)", 0)]
    [InlineData("hypot(3, 4)", 5)]
    public void BuiltIn_GivesTheExpectedValue(string expression, double expected) =>
        Assert.Equal(expected, Eval(expression), 1e-12);

    [Theory]
    [InlineData("round(2.4)", 2)]
    [InlineData("round(2.5)", 3)]
    [InlineData("round(-2.5)", -3)]
    [InlineData("round(0.125, 2)", 0.13)]
    public void Round_TakesOptionalDigits_AndRoundsHalvesAwayFromZero(string expression, double expected) =>
        Assert.Equal(expected, Eval(expression), 1e-12);

    [Fact]
    public void Round_WithNegativeDigits_IsARuntimeError() =>
        Assert.ThrowsAny<Exception>(() => Eval("round(1234.5, -2)"));

    [Fact]
    public void Random_StaysInItsRange()
    {
        for (int i = 0; i < 200; i++)
        {
            double unit = Eval("random()");
            Assert.InRange(unit, 0, 1);
            Assert.NotEqual(1, unit);
            double ranged = Eval("random(-5, 5)");
            Assert.InRange(ranged, -5, 5);
            Assert.NotEqual(5, ranged);
        }
        Assert.Equal(3, Eval("random(3, 3)"));
    }

    [Fact]
    public void Random_WithMinAboveMax_IsARuntimeError() =>
        Assert.ThrowsAny<Exception>(() => Eval("random(5)"));

    [Fact]
    public void Clamp_WithMinAboveMax_IsARuntimeError() =>
        Assert.ThrowsAny<Exception>(() => Eval("clamp(5, 10, 0)"));

    [Fact]
    public void Log_OfZeroAndNegative_FollowsDoubleRules()
    {
        Assert.Equal(double.NegativeInfinity, Eval("log(0)"));
        Assert.True(double.IsNaN(Eval("log(-1)")));
    }
}
