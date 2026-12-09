using OpenCvSharp;

namespace Fishbone.Plugins.OpenCV.Tests;

public class ReflectiveOpenCVTests
{
    private static FishboneConfiguration ConfigWithOpenCV(Mat source)
    {
        var config = new FishboneConfiguration();
        new OpenCVPlugin().Register(config);
        config.AddValue("src", source);
        return config;
    }

    [Fact]
    public void CvtColor_WritesResultBackIntoScriptAllocatedMat()
    {
        using var src = new Mat(rows: 4, cols: 6, type: MatType.CV_8UC3, s: new Scalar(128, 64, 32));
        var config = ConfigWithOpenCV(src);

        var env = FishboneProgram.Run("""
let dst = cv.Mat();
cv.cvt_color(src, dst, cv.ColorConversionCodes.BGR2GRAY);
""", config);

        var dst = Assert.IsType<Mat>(env.GetValue("dst"));
        Assert.False(dst.Empty());        // the op actually ran and filled dst
        Assert.Equal(1, dst.Channels());  // BGR -> single gray channel
        Assert.Equal(4, dst.Rows);
        Assert.Equal(6, dst.Cols);
    }

    [Fact]
    public void Resize_UsesListToSizeConverterAndOptionalDefaults()
    {
        // exercises the [w, h] list -> Size converter and the omitted optional fx/fy/interpolation
        using var src = new Mat(rows: 4, cols: 6, type: MatType.CV_8UC1, s: Scalar.All(255));
        var config = ConfigWithOpenCV(src);

        var env = FishboneProgram.Run("""
let dst = cv.Mat();
cv.resize(src, dst, [3, 2]);
""", config);

        var dst = Assert.IsType<Mat>(env.GetValue("dst"));
        Assert.Equal(2, dst.Rows);   // size is (width, height) -> 3 cols, 2 rows
        Assert.Equal(3, dst.Cols);
    }

    [Fact]
    public void ReturnValueOperation_FlowsBackToScript()
    {
        // cv.count_non_zero returns an int directly (no output Mat), proving return-style ops bind too
        using var src = new Mat(rows: 2, cols: 2, type: MatType.CV_8UC1, s: Scalar.All(255));
        var config = ConfigWithOpenCV(src);

        var env = FishboneProgram.Run("let n = cv.count_non_zero(src);", config);

        Assert.Equal(4, Convert.ToInt32(env.GetValue("n")));
    }

    [Fact]
    public void EverythingIsInTheCvNamespace()
    {
        var config = new FishboneConfiguration();
        new OpenCVPlugin().Register(config);

        Assert.All(config.BuiltIns.Keys, name => Assert.StartsWith("cv.", name));
        var symbols = config.Describe().Symbols.ToDictionary(symbol => symbol.Name, symbol => symbol.Kind);
        Assert.Equal(FishboneSymbolKind.Namespace, symbols["cv"]);
        Assert.Equal(FishboneSymbolKind.Type, symbols["cv.Mat"]);
        Assert.Equal(FishboneSymbolKind.Function, symbols["cv.canny"]);
        Assert.Equal(FishboneSymbolKind.Type, symbols["cv.ColorConversionCodes"]);
    }
}