using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meridian.QuantScript.Tests;

public sealed class RoslynScriptCompilerTests
{
    private static RoslynScriptCompiler BuildCompiler(QuantScriptOptions? options = null) =>
        new(Options.Create(options ?? new QuantScriptOptions()), NullLogger<RoslynScriptCompiler>.Instance);

    // ── Successful compilation ────────────────────────────────────────────────

    [Fact]
    public async Task CompileAsync_ValidSource_ReturnsSuccess()
    {
        var compiler = BuildCompiler();

        var result = await compiler.CompileAsync("var x = 1 + 1;");

        result.Success.Should().BeTrue();
        result.Diagnostics.Should().BeEmpty();
        result.CompilationTime.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [Fact]
    public async Task CompileAsync_ValidSource_CompletesWithinConfiguredTimeout()
    {
        var options = new QuantScriptOptions { CompilationTimeoutSeconds = 15 };
        var compiler = BuildCompiler(options);

        var result = await compiler.CompileAsync("System.Math.Sqrt(4);");

        result.Success.Should().BeTrue();
        result.CompilationTime.Should().BeLessThan(TimeSpan.FromSeconds(options.CompilationTimeoutSeconds));
    }

    [Fact]
    public async Task CompileAsync_ValidScript_ReturnsSuccess_Alt()
    {
        var compiler = BuildCompiler();
        var result = await compiler.CompileAsync("// empty script");
        result.Success.Should().BeTrue();
        result.Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Meridian.Contracts.Domain.Models.HistoricalBar")]
    [InlineData("Meridian.Contracts.Api.UiApiRoutes")]
    public async Task CompileAsync_ScriptNamingAContractType_CompilesFromEitherContractsAssembly(string type)
    {
        var result = await BuildCompiler().CompileAsync($"typeof({type}).Name");

        result.Success.Should().BeTrue(string.Join("; ", result.Diagnostics));
    }

    // ── Error detection ───────────────────────────────────────────────────────

    [Fact]
    public async Task CompileAsync_SyntaxError_ReturnsFailed()
    {
        var compiler = BuildCompiler();

        var result = await compiler.CompileAsync("this is not valid csharp !!!;");

        result.Success.Should().BeFalse();
        result.Diagnostics.Should().NotBeEmpty();
    }

    [Fact]
    public async Task CompileAsync_SyntaxError_DiagnosticsContainLineInfo()
    {
        var compiler = BuildCompiler();

        var result = await compiler.CompileAsync("int x = \"oops\";");

        result.Success.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Line >= 1);
    }

    [Fact]
    public async Task CompileAsync_EmptySource_ThrowsArgumentException()
    {
        var compiler = BuildCompiler();

        await Assert.ThrowsAsync<ArgumentException>(
            () => compiler.CompileAsync(string.Empty));
    }

    [Fact]
    public async Task CompileAsync_WhiteSpaceOnlySource_ThrowsArgumentException()
    {
        var compiler = BuildCompiler();

        await Assert.ThrowsAsync<ArgumentException>(
            () => compiler.CompileAsync("   "));
    }

    // ── Caching ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task CompileAsync_SameSourceTwice_SecondCallReturnsCacheHit()
    {
        var compiler = BuildCompiler();
        const string source = "var x = 42;";

        var first = await compiler.CompileAsync(source);
        var second = await compiler.CompileAsync(source);

        first.Success.Should().BeTrue();
        second.Success.Should().BeTrue();
        // Cache hit is reported with zero compile time
        second.CompilationTime.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task CompileAsync_SameSource_CachesCompilation()
    {
        var compiler = BuildCompiler();
        var source = "var x = 42;";
        await compiler.CompileAsync(source);
        var second = await compiler.CompileAsync(source);
        second.Success.Should().BeTrue();
    }

    [Fact]
    public async Task CompileAsync_DifferentSources_BothCompileIndependently()
    {
        var compiler = BuildCompiler();

        var r1 = await compiler.CompileAsync("var a = 1;");
        var r2 = await compiler.CompileAsync("var b = 2;");

        r1.Success.Should().BeTrue();
        r2.Success.Should().BeTrue();
    }

    [Fact]
    public async Task CompileAsync_SafeMode_BlocksScriptLevelAssemblyReferences()
    {
        var compiler = BuildCompiler(new QuantScriptOptions { EnableUnsafeScripts = false });
        var source = "#r \"System.Xml\"\nvar x = 1;";

        var result = await compiler.CompileAsync(source);

        result.Success.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Message.Contains("disabled in safe mode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CompileAsync_SafeMode_BlocksPathBasedSourceLoading()
    {
        var compiler = BuildCompiler(new QuantScriptOptions { EnableUnsafeScripts = false });
        var source = "#load \"helpers/common.csx\"\nvar x = 1;";

        var result = await compiler.CompileAsync(source);

        result.Success.Should().BeFalse();
        result.Diagnostics.Should().NotBeEmpty();
    }


    [Fact]
    public async Task CompileAsync_SafeMode_BlocksSystemIoAccess()
    {
        var compiler = BuildCompiler(new QuantScriptOptions { EnableUnsafeScripts = false });
        var source = "var text = System.IO.File.ReadAllText(\"/tmp/a.txt\");";

        var result = await compiler.CompileAsync(source);

        result.Success.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Message.Contains("System.IO", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompileAsync_UnsafeMode_AllowsSystemIoAccessSyntax()
    {
        var compiler = BuildCompiler(new QuantScriptOptions { EnableUnsafeScripts = true });
        var source = "var text = System.IO.File.ReadAllText(\"/tmp/a.txt\");";

        var result = await compiler.CompileAsync(source);

        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task CompileAsync_UnsafeMode_AllowsScriptLevelAssemblyReferences()
    {
        var compiler = BuildCompiler(new QuantScriptOptions { EnableUnsafeScripts = true });
        var source = "#r \"System.Xml\"\nusing System.Xml;\nvar doc = new XmlDocument();";

        var result = await compiler.CompileAsync(source);

        result.Success.Should().BeTrue();
    }

    // ── Cancellation ─────────────────────────────────────────────────────────

    [Fact]
    public async Task CompileAsync_CancelledToken_ThrowsOrReturnsBeforeComplete()
    {
        var compiler = BuildCompiler();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> act = () => compiler.CompileAsync("var z = 1;", cts.Token);
        await act.Should().CompleteWithinAsync(TimeSpan.FromSeconds(5));
    }

    // ── ExtractParameters ─────────────────────────────────────────────────────

    [Fact]
    public void ExtractParameters_EmptySource_ReturnsEmpty()
    {
        var compiler = BuildCompiler();

        var result = compiler.ExtractParameters("var x = 1;");

        result.Should().BeEmpty();
    }

    [Fact]
    public void ExtractParameters_NoParams_ReturnsEmpty()
    {
        var compiler = BuildCompiler();
        var result = compiler.ExtractParameters("var x = 42;");
        result.Should().BeEmpty();
    }

    [Fact]
    public void ExtractParameters_ValidParam_ReturnsDescriptor()
    {
        var compiler = BuildCompiler();
        var source = """
            // @param period:Period:14:5:200:RSI window
            int period = 14;
            """;
        var result = compiler.ExtractParameters(source);
        result.Should().HaveCount(1);
        var p = result[0];
        p.Name.Should().Be("period");
        p.Label.Should().Be("Period");
        p.DefaultValue.Should().Be(14);
        p.Min.Should().Be(5);
        p.Max.Should().Be(200);
        p.Description.Should().Be("RSI window");
    }

    [Fact]
    public void ExtractParameters_MultipleParams_ReturnsAll()
    {
        var compiler = BuildCompiler();
        var source = """
            // @param fast:Fast Period:12:2:50:
            // @param slow:Slow Period:26:5:200:
            int fast = 12;
            int slow = 26;
            """;
        var result = compiler.ExtractParameters(source);
        result.Should().HaveCount(2);
    }

    [Fact]
    public void ExtractParameters_ParamCalls_ReturnRuntimeDescriptorShape()
    {
        var compiler = BuildCompiler();
        var source = """
            var lookback = Param<int>("lookback", 20, 5, 100, "Window length");
            """;

        var result = compiler.ExtractParameters(source);

        result.Should().ContainSingle();
        result[0].Name.Should().Be("lookback");
        result[0].TypeName.Should().Be("int");
        result[0].DefaultValue.Should().Be(20);
        result[0].Min.Should().Be(5);
        result[0].Max.Should().Be(100);
        result[0].Description.Should().Be("Window length");
    }

    [Theory]
    [InlineData("var value = Param(\"lookback\", 20);")]
    [InlineData("var value = Param(defaultValue: 20, name: \"lookback\");")]
    [InlineData("const int window = 10; var value = Param<int>(\"look\" + \"back\", window * 2);")]
    public void ExtractParameters_StaticInferredAndNamedCalls_ReturnCompleteDescriptors(string source)
    {
        var result = BuildCompiler().ExtractParameters(source);

        result.Should().ContainSingle().Which.Should().Be(
            new ParameterDescriptor("lookback", "int", "lookback", 20));
    }

    [Theory]
    [InlineData("int", 0)]
    [InlineData("long", 0L)]
    [InlineData("float", 0f)]
    [InlineData("double", 0d)]
    [InlineData("bool", false)]
    [InlineData("string", null)]
    public void ExtractParameters_OmittedDefaults_MatchRuntimeDefaults(string typeName, object? expected)
    {
        var result = BuildCompiler().ExtractParameters($"var value = Param<{typeName}>(\"value\");");

        result.Should().ContainSingle().Which.DefaultValue.Should().Be(expected);
    }

    [Fact]
    public void ExtractParameters_NamedMetadata_UsesBoundArgumentOrder()
    {
        var result = BuildCompiler().ExtractParameters(
            "var value = Param<int>(max: 100, name: \"lookback\", description: \" Window \", min: 5, defaultValue: 20);");

        result.Should().ContainSingle().Which.Should().Be(
            new ParameterDescriptor("lookback", "int", "lookback", 20, 5, 100, "Window"));
    }

    [Theory]
    [InlineData("#load \"parameters.csx\"\nvar value = 20;")]
    [InlineData("#r \"parameters.dll\"\nvar value = 20;")]
    [InlineData("var name = \"lookback\"; var value = Param(name, 20);")]
    [InlineData("var fallback = 20; var value = Param(\"lookback\", fallback);")]
    [InlineData("var value = Param<int>(\"lookback\", 20, min: Math.Abs(-5));")]
    [InlineData("var value = Param<int>(\"lookback\", 20, description: DateTime.Now.ToString());")]
    [InlineData("var value = Param<DateTime>(\"lookback\", default);")]
    [InlineData("var value = Param<int>(\"lookback\", 20, min: 30, max: 10);")]
    [InlineData("var value = Param<double>(\"lookback\", double.NaN);")]
    [InlineData("var value = Param<int>(\"lookback\", 20, max: double.PositiveInfinity);")]
    [InlineData("var value = Param<int>(\" \", 20);")]
    [InlineData("var value = Param<int>(\"lookback\", \"invalid\");")]
    [InlineData("var value = Param<int>(defaultValue: 20);")]
    [InlineData("var getter = Param<int>; var value = getter(\"lookback\", 20);")]
    [InlineData("dynamic fallback = 20; var value = Param(\"lookback\", fallback);")]
    public void ExtractParameters_UnsupportedCallInMixedSource_RejectsEntireExtraction(string unsupported)
    {
        var source = "var supported = Param<int>(\"supported\", 10);\n" + unsupported;

        Action act = () => BuildCompiler().ExtractParameters(source);

        act.Should().Throw<ParameterExtractionException>().WithMessage("*extraction is incomplete*");
    }

    [Fact]
    public void ExtractParameters_ConflictingRepeatedNames_RejectsEntireExtraction()
    {
        const string source = "var first = Param(\"value\", 10); var second = Param(\"value\", 20);";

        Action act = () => BuildCompiler().ExtractParameters(source);

        act.Should().Throw<ParameterExtractionException>().WithMessage("*conflicting declarations*");
    }

    [Fact]
    public void ExtractParameters_UnrelatedMethodNamedParam_IsNotAGlobalsParameter()
    {
        const string source = "class Other { public static int Param(string name, int value) => value; } var value = Other.Param(\"other\", 20);";

        BuildCompiler().ExtractParameters(source).Should().BeEmpty();
    }

    [Fact]
    public void ExtractParameters_ScriptParamDeclarations_AreDiscovered()
    {
        var compiler = BuildCompiler();
        var source = """
            [ScriptParam("Fast Window", Default = 12, Min = 5, Max = 50, Description = "Used before first run")]
            int fastWindow = 12;
            """;

        var result = compiler.ExtractParameters(source);

        result.Should().ContainSingle();
        result[0].Name.Should().Be("fastWindow");
        result[0].Label.Should().Be("Fast Window");
        result[0].DefaultValue.Should().Be(12);
        result[0].Min.Should().Be(5);
        result[0].Max.Should().Be(50);
        result[0].Description.Should().Be("Used before first run");
    }

    [Fact]
    public void ExtractParameters_WhenMultipleDiscoverySourcesExist_PrefersParamCallsThenAttributesThenComments()
    {
        var compiler = BuildCompiler();
        var source = """
            // @param lookback:Legacy Lookback:10:1:20:legacy
            [ScriptParam("Attribute Lookback", Default = 11, Min = 2, Max = 30, Description = "attribute")]
            int lookback = 11;
            var resolved = Param<int>("lookback", 14, 3, 40, "runtime");
            """;

        var result = compiler.ExtractParameters(source);

        result.Should().ContainSingle();
        result[0].Name.Should().Be("lookback");
        result[0].DefaultValue.Should().Be(14);
        result[0].Min.Should().Be(3);
        result[0].Max.Should().Be(40);
        result[0].Description.Should().Be("runtime");
    }
}
