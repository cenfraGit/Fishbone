using System.Text;

namespace Fishbone.Tests;

/// <summary>
/// A built-in registered under a dotted name, like <c>camera.tools.scale</c>, is called by
/// that full name. The parts before the last one are namespaces.
/// </summary>
public class DottedBuiltInTests
{
    private static FishboneConfiguration Config() => new FishboneConfiguration()
        .AddBuiltIn("camera.tools.scale", (Func<int, int>)(x => x * 2))
        .AddBuiltIn("camera.version", "1.0")
        .AddBuiltIn("camera.make", (Func<StringBuilder>)(() => new StringBuilder()));

    private static object? Run(string code, FishboneConfiguration? config = null) =>
        FishboneProgram.Run(code, config ?? Config()).GetValue("r");

    // ----------------------------------------------------------------------------
    // running
    // ----------------------------------------------------------------------------

    [Fact]
    public void CallByFullName()
    {
        Assert.Equal(42, Run("let r = camera.tools.scale(21);"));
    }

    [Fact]
    public void ANamespaceCanBeKeptInAVariable()
    {
        Assert.Equal(10, Run("let t = camera.tools; let r = t.scale(5);"));
    }

    [Fact]
    public void PastTheNamespace_ItsNormalMemberAccess()
    {
        Assert.Equal(3, Run("let r = camera.version.Length;"));
    }

    [Fact]
    public void AMissingMember_SaysWhichNamespace()
    {
        var error = Assert.ThrowsAny<FishboneRuntimeException>(() => Run("let r = camera.tools.scal(1);"));
        Assert.Contains("Namespace 'camera.tools' has no member 'scal'", error.Message);
    }

    [Fact]
    public void NamespacesAreReadOnly()
    {
        var error = Assert.ThrowsAny<FishboneRuntimeException>(() => Run("camera.version = \"2\";"));
        Assert.Contains("read-only", error.Message);
    }

    [Fact]
    public void AScriptName_HidesTheNamespace()
    {
        Assert.Equal(5, Run("let camera = 5; let r = camera;"));
        Assert.Equal(3, Run("func f(camera) { return camera; } let r = f(3);"));
    }

    [Fact]
    public void CallErrors_NameTheFullName()
    {
        var error = Assert.ThrowsAny<FishboneRuntimeException>(() => Run("let r = camera.tools.scale(\"no\");"));
        Assert.Contains("'camera.tools.scale'", error.Message);
    }

    [Fact]
    public void WithMemberAccessDisabled_NamespacesStillWork_ButNotWhatsPastThem()
    {
        var config = Config();
        config.EnableMemberAccess = false;

        Assert.Equal(8, Run("let r = camera.tools.scale(4);", config));
        var error = Assert.ThrowsAny<FishboneRuntimeException>(() => Run("let r = camera.version.Length;", config));
        Assert.Contains("disabled", error.Message);
    }

    [Fact]
    public void ATypeCanHaveADottedName()
    {
        var config = new FishboneConfiguration().AddType(typeof(StringBuilder), "text.Builder");

        Assert.IsType<StringBuilder>(Run("let r = text.Builder();", config));
    }

    [Theory]
    [InlineData("let r = camera.Members;")]
    [InlineData("let r = camera.Name;")]
    [InlineData("let r = camera.GetType();")]
    public void ANamespacesOwnMembers_CantBeReached(string code)
    {
        var error = Assert.ThrowsAny<FishboneRuntimeException>(() => Run(code));
        Assert.Contains("Namespace 'camera' has no member", error.Message);
    }

    [Fact]
    public void ANamespaceShowsAsItsName()
    {
        Assert.Equal("namespace camera.tools", Run("let r = $\"{camera.tools}\";"));
    }

    // ----------------------------------------------------------------------------
    // registering
    // ----------------------------------------------------------------------------

    [Theory]
    [InlineData("a.if.b")]
    [InlineData("a..b")]
    [InlineData("a.1b")]
    [InlineData("a.b-c")]
    [InlineData("a.int")]
    public void EveryPartMustBeAnIdentifier(string name)
    {
        Assert.Throws<ArgumentException>(() => new FishboneConfiguration().AddBuiltIn(name, 1));
    }

    [Fact]
    public void APlainName_KeepsTheOldRules()
    {
        var config = new FishboneConfiguration().AddBuiltIn("my-func", 1);

        Assert.Equal(1, config.BuiltIns["my-func"]);
        Assert.Throws<ArgumentException>(() => new FishboneConfiguration().AddBuiltIn("int", 1));
    }

    [Theory]
    [InlineData("a", "a.b")]
    [InlineData("a.b", "a.b.c")]
    public void ANameCantBeANamespaceAndABuiltIn_ForARunOrADescription(string first, string second)
    {
        var config = new FishboneConfiguration().AddBuiltIn(second, 2).AddBuiltIn(first, 1);

        var run = Assert.Throws<FishboneConfigurationException>(() => FishboneProgram.Run("let r = 1;", config));
        Assert.Equal([first], run.Names);
        Assert.Throws<FishboneConfigurationException>(() => config.Describe());
    }

    // ----------------------------------------------------------------------------
    // describing and analyzing
    // ----------------------------------------------------------------------------

    [Fact]
    public void TheDescription_HasTheNamespacesAndTheFullNames()
    {
        var symbols = Config().Describe().Symbols.ToDictionary(symbol => symbol.Name, symbol => symbol.Kind);

        Assert.Equal(FishboneSymbolKind.Namespace, symbols["camera"]);
        Assert.Equal(FishboneSymbolKind.Namespace, symbols["camera.tools"]);
        Assert.Equal(FishboneSymbolKind.Function, symbols["camera.tools.scale"]);
        Assert.Equal(FishboneSymbolKind.Constant, symbols["camera.version"]);
    }

    [Fact]
    public void AValueNamedLikeTheRoot_HidesTheNamespaceInTheDescription()
    {
        var names = Config().AddValue("camera", 5).Describe().Symbols.Select(symbol => symbol.Name).ToList();

        Assert.Contains("camera", names);
        Assert.DoesNotContain("camera.tools.scale", names);
    }

    private static List<string>? Completions(string text)
    {
        var analysis = FishboneAnalysis.Analyze("", Config().Describe());
        return analysis.CompletionsAt(text, text.Length)?.Items.Select(item => item.Text).ToList();
    }

    [Fact]
    public void Completion_OffersTheRoot_NotTheFullNames()
    {
        var items = Completions("cam")!;

        Assert.Contains("camera", items);
        Assert.DoesNotContain(items, item => item.Contains('.'));
    }

    [Fact]
    public void Completion_AfterANamespace_ListsWhatsDirectlyInIt()
    {
        Assert.Equal(["make", "tools", "version"], Completions("camera.")!.Order());
        Assert.Equal(["scale"], Completions("camera.tools.s"));
    }

    [Fact]
    public void Completion_AfterAScriptVariableWithTheRootsName_IsntTheNamespace()
    {
        var analysis = FishboneAnalysis.Analyze("let camera = \"text\";\n", Config().Describe());
        string text = "let camera = \"text\";\ncamera.";

        var items = analysis.CompletionsAt(text, text.Length)!.Items.Select(item => item.Text).ToList();

        Assert.Contains("Length", items);
        Assert.DoesNotContain("tools", items);
    }

    [Fact]
    public void Completion_KnowsWhatADottedFunctionReturns()
    {
        var analysis = FishboneAnalysis.Analyze("let sb = camera.make();\n", Config().Describe());
        string text = "let sb = camera.make();\nsb.App";

        Assert.Contains("Append", analysis.CompletionsAt(text, text.Length)!.Items.Select(item => item.Text));
    }

    [Fact]
    public void SignatureHelp_NamesTheFullName()
    {
        var analysis = FishboneAnalysis.Analyze("", Config().Describe());
        string text = "camera.tools.scale(";

        var call = analysis.CallAt(text, text.Length)!;

        Assert.Equal("camera.tools.scale", call.Name);
        Assert.Equal("x", Assert.Single(Assert.Single(call.Signatures).Parameters).Name);
    }

    [Theory]
    [InlineData("camera.tools.scal(1);", "Namespace 'camera.tools' has no member 'scal'.")]
    [InlineData("camera.tool.scale(1);", "Namespace 'camera' has no member 'tool'.")]
    [InlineData("let n = camera.version.Lenght;", "Type 'String' does not have a public member named 'Lenght'.")]
    public void Diagnostics_UnderlineAMissingMember_Once(string code, string message)
    {
        var diagnostic = Assert.Single(FishboneAnalysis.Analyze(code, Config().Describe()).Diagnostics);
        Assert.Equal(message, diagnostic.Message);
    }

    [Theory]
    [InlineData("let r = camera.tools.scale(1);")]
    [InlineData("func f(camera) { return camera.anything; }")]
    public void Diagnostics_LeaveValidAndHiddenNamesAlone(string code)
    {
        Assert.Empty(FishboneAnalysis.Analyze(code, Config().Describe()).Diagnostics);
    }

    [Fact]
    public void WatchCompletion_OfANamespaceInAVariable_ListsItsMembers()
    {
        const string source = "let t = camera.tools;\n";
        var config = Config();
        var values = FishboneProgram.Run(source, config);
        var analysis = FishboneAnalysis.Analyze(source, config.Describe());

        var items = analysis.WatchCompletionsAt(source, 99, "t.", 2, expression => FishboneExpression.Evaluate(expression, values, config));

        Assert.Equal(["scale"], items!.Items.Select(item => item.Text));
    }
}
