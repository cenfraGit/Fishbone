// --------------------------------------------------------------------------------
// MathPlugin.cs
//
// adds basic math functionality to a fishbone script.
// --------------------------------------------------------------------------------

namespace Fishbone.Plugins.Math;

public sealed class MathPlugin : IFishbonePlugin
{
    // a script sees the defaults of Invoke, so these let one name take fewer arguments
    private delegate double RoundFunction(double value, int digits = 0);
    private delegate double RandomFunction(double min = 0, double max = 1);

    public void Register(FishboneConfiguration config)
    {
        // constants
        config.BuiltIns["PI"] = System.Math.PI;
        config.BuiltIns["E"] = System.Math.E;

        config.BuiltIns["abs"] = new Func<double, double>(System.Math.Abs);
        // halves go away from zero (2.5 is 3), not to the even neighbor that System.Math.Round picks
        config.BuiltIns["round"] = new RoundFunction((value, digits) => System.Math.Round(value, digits, MidpointRounding.AwayFromZero));
        config.BuiltIns["min"] = new Func<double, double, double>(System.Math.Min);
        config.BuiltIns["max"] = new Func<double, double, double>(System.Math.Max);
        config.BuiltIns["pow"] = new Func<double, double, double>(System.Math.Pow);
        config.BuiltIns["sqrt"] = new Func<double, double>(System.Math.Sqrt);
        config.BuiltIns["exp"] = new Func<double, double>(System.Math.Exp);
        config.BuiltIns["log"] = new Func<double, double>(System.Math.Log);
        config.BuiltIns["log10"] = new Func<double, double>(System.Math.Log10);
        config.BuiltIns["floor"] = new Func<double, double>(System.Math.Floor);
        config.BuiltIns["ceil"] = new Func<double, double>(System.Math.Ceiling);
        config.BuiltIns["sign"] = new Func<double, int>(System.Math.Sign);
        config.BuiltIns["clamp"] = new Func<double, double, double, double>(System.Math.Clamp);
        config.BuiltIns["hypot"] = new Func<double, double, double>((x, y) => System.Math.Sqrt(x * x + y * y));

        // min inclusive, max exclusive, like Random.NextDouble
        config.BuiltIns["random"] = new RandomFunction((min, max) => max >= min
            ? min + Random.Shared.NextDouble() * (max - min)
            : throw new ArgumentException($"random: min ({min}) is more than max ({max})."));

        // trigonometry, in radians
        config.BuiltIns["sin"] = new Func<double, double>(System.Math.Sin);
        config.BuiltIns["cos"] = new Func<double, double>(System.Math.Cos);
        config.BuiltIns["tan"] = new Func<double, double>(System.Math.Tan);
        config.BuiltIns["asin"] = new Func<double, double>(System.Math.Asin);
        config.BuiltIns["acos"] = new Func<double, double>(System.Math.Acos);
        config.BuiltIns["atan"] = new Func<double, double>(System.Math.Atan);
        config.BuiltIns["atan2"] = new Func<double, double, double>(System.Math.Atan2);
        config.BuiltIns["radians"] = new Func<double, double>(degrees => degrees * System.Math.PI / 180);
        config.BuiltIns["degrees"] = new Func<double, double>(radians => radians * 180 / System.Math.PI);
    }
}