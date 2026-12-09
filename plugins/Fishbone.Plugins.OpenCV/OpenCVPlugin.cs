using Fishbone.Interpreter;
using OpenCvSharp;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;

namespace Fishbone.Plugins.OpenCV;

/// <summary>
/// Exposes OpenCV's <see cref="Cv2"/> operations to Fishbone by reflection. Everything goes in the
/// <c>cv</c> namespace. Each public static method is bound under its snake-case name (for example
/// <c>cv.cvt_color</c>, <c>cv.gaussian_blur</c>, <c>cv.canny</c>) and called with native syntax. Because OpenCV writes its
/// output into a destination <c>Mat</c> passed in (rather than returning it), scripts allocate the
/// destination themselves and read it back afterwards:
///
/// <code>
/// let dst = cv.Mat();
/// cv.cvt_color(src, dst, cv.ColorConversionCodes.BGR2GRAY);   // dst is filled in place
/// </code>
///
/// The wrapper-type conversions that make this work (<c>Mat</c> to InputArray/OutputArray, lists to
/// Size/Scalar/Point) are registered as Fishbone type converters; optional OpenCV parameters may be
/// omitted and take their defaults. Every enum those operations take is registered too, so scripts
/// can name its values (<c>cv.ColorConversionCodes.BGR2GRAY</c>).
/// </summary>
public sealed partial class OpenCVPlugin : IFishbonePlugin
{
    private static int _nativeResolverRegistered;
    private static AssemblyDependencyResolver? _dependencyResolver;

    public void Register(FishboneConfiguration config)
    {
        EnsureNativeResolver();

        // construct Mats from scripts: 'let dst = cv.Mat();'
        config.AddType<Mat>("cv.Mat");

        RegisterConverters(config);
        RegisterCv2Operations(config);
        config.AddVisualizer<Mat>(OpenCVVisualizer.ToImage, OpenCVVisualizer.CanShow);
    }

    private static void RegisterConverters(FishboneConfiguration config)
    {
        config.AddTypeConverter(typeof(InputArray), OpenCVConverters.ToInputArray);
        config.AddTypeConverter(typeof(OutputArray), OpenCVConverters.ToOutputArray);
        config.AddTypeConverter(typeof(InputOutputArray), OpenCVConverters.ToInputOutputArray);
        config.AddTypeConverter(typeof(Size), OpenCVConverters.ToSize);
        config.AddTypeConverter(typeof(Point), OpenCVConverters.ToPoint);
        config.AddTypeConverter(typeof(Scalar), OpenCVConverters.ToScalar);
    }

    private static void RegisterCv2Operations(FishboneConfiguration config)
    {
        var methods = typeof(Cv2)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(IsExposable);

        // group overloads under one name so a call resolves across all of them. the cv namespace
        // keeps them apart from other plugins' built-ins
        foreach (var overloads in methods.GroupBy(method => "cv." + ToSnakeCase(method.Name)))
            config.AddBuiltIn(overloads.Key, new BoundMethod(target: null, overloads.ToArray()));

        // register the enums the operations take, so scripts can write cv.ColorConversionCodes.BGR2GRAY
        var enumTypes = methods
            .SelectMany(method => method.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .Where(type => type.IsEnum)
            .Distinct();
        foreach (var enumType in enumTypes)
            config.AddType(enumType, "cv." + enumType.Name);
    }

    /// <summary>
    /// Filters out methods the interop path cannot invoke: generic definitions, operators/accessors,
    /// and anything taking a pointer. Methods whose parameters reference OpenCV types without a
    /// registered converter are still bound.
    /// </summary>
    private static bool IsExposable(MethodInfo method)
    {
        if (method.IsSpecialName || method.IsGenericMethodDefinition)
            return false;

        foreach (var parameter in method.GetParameters())
        {
            var type = parameter.ParameterType;
            if (type.IsPointer || (type.IsByRef && type.GetElementType()!.IsPointer))
                return false;
        }

        return true;
    }

    public static string ToSnakeCase(string pascal)
    {
        var result = AcronymPattern().Replace(pascal, "$1_$2");
        result = WordBoundaryPattern().Replace(result, "$1_$2");
        return result.ToLowerInvariant();
    }

    [GeneratedRegex(@"([A-Z]+)([A-Z][a-z])")]
    private static partial Regex AcronymPattern();

    [GeneratedRegex(@"([a-z0-9])([A-Z])")]
    private static partial Regex WordBoundaryPattern();

    private static void EnsureNativeResolver()
    {
        if (Interlocked.Exchange(ref _nativeResolverRegistered, 1) == 1)
            return;

        var pluginPath = typeof(OpenCVPlugin).Assembly.Location;
        if (string.IsNullOrEmpty(pluginPath))
            return;

        _dependencyResolver = new AssemblyDependencyResolver(pluginPath);

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Cv2).Assembly, (libraryName, _, _) =>
            {
                var resolved = _dependencyResolver.ResolveUnmanagedDllToPath(libraryName);
                if (resolved is not null && NativeLibrary.TryLoad(resolved, out var handle))
                    return handle;
                return IntPtr.Zero;
            });
        }
        catch (InvalidOperationException)
        {
        }
    }
}