using System.Diagnostics;
using Tamp;
using Xunit;
using Xunit.Abstractions;

namespace Tamp.MsDeploy.Tests;

/// <summary>
/// #17: msdeploy reads its raw command line, not argv, so what counts is the text the child process receives.
/// </summary>
public sealed class CommandLineTests
{
    private readonly ITestOutputHelper _output;

    public CommandLineTests(ITestOutputHelper output) => _output = output;

    private static Tool FakeTool() => new(AbsolutePath.Create(
        OperatingSystem.IsWindows() ? @"C:\fake\msdeploy.exe" : "/fake/msdeploy"));

    private static CommandPlan Plan(MsDeployProvider dest, Action<SyncSettings>? more = null) =>
        MsDeploy.Sync(FakeTool(), s =>
        {
            s.SetSource(MsDeployProvider.ContentPath("publish")).SetDestination(dest);
            more?.Invoke(s);
        });

    private static string Refusal(MsDeployProvider dest, Action<SyncSettings>? more = null) =>
        Assert.Throws<InvalidOperationException>(() => Plan(dest, more)).Message;

    private CaptureResult Run(CommandPlan plan)
    {
        var clock = Stopwatch.StartNew();
        var result = ProcessRunner.Capture(plan);
        _output.WriteLine($"$ {plan.Executable} [{string.Join(" | ", plan.Arguments)}]");
        _output.WriteLine($"exit {result.ExitCode} after {clock.Elapsed}");
        foreach (var line in result.Lines) _output.WriteLine($"  [{line.Type}] {line.Text}");
        return result;
    }

    // ---- The plan ----

    [Fact]
    public void Value_With_Space_Is_Quoted_And_Cut_At_The_Space()
    {
        var plan = Plan(MsDeployProvider.IisApp("Default Web Site/MyApp"));

        Assert.Equal(
            ["-verb:sync", "-source:contentPath=publish", "-dest:iisApp='Default", "Web", "Site/MyApp'"],
            plan.Arguments);
    }

    [Fact]
    public void Dump_Source_With_Space_Is_Quoted_And_Cut_At_The_Space()
    {
        var plan = MsDeploy.Dump(FakeTool(), s => s.SetSource(MsDeployProvider.ContentPath(@"C:\a b\")));

        Assert.Equal(["-verb:dump", @"-source:contentPath='C:\a", @"b\'"], plan.Arguments);
    }

    [Fact]
    public void Every_Setting_With_A_Space_Is_Quoted_On_Its_Own()
    {
        var plan = Plan(
            MsDeployProvider.IisApp("My Site")
                .WithComputerName("https://web1.example.com:8172/msdeploy.axd?site=My Site")
                .WithCredentials("deploy bot", new Secret("PW", "p@ss"))
                .WithExtraSetting("includeAcls=false")
                .WithExtraSetting("prefetch=a b"),
            s => s
                .AddSkipRule(MsDeploySkipRule.DirPath(@"\\My Logs$"))
                .SetWhatIf());

        Assert.Equal(
            "-verb:sync -source:contentPath=publish "
            + "-dest:iisApp='My Site',computerName='https://web1.example.com:8172/msdeploy.axd?site=My Site',"
            + "userName='deploy bot',password=p@ss,authType=Basic,includeAcls=false,prefetch='a b' "
            + @"-skip:objectName=dirPath,absolutePath='\\My Logs$' -whatif",
            string.Join(' ', plan.Arguments));
        Assert.DoesNotContain(plan.Arguments, a => a.Any(char.IsWhiteSpace) || a.Contains('"'));
    }

    [Fact]
    public void Password_Stays_In_One_Argument_So_That_Redaction_Finds_It()
    {
        var plan = Plan(MsDeployProvider.IisApp("My Site").WithCredentials("deploy bot", new Secret("PW", "p@ss,w0rd")));

        Assert.Single(plan.Arguments, a => a.Contains("p@ss,w0rd", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("p,w")]
    [InlineData("'p,w'")] // quoted by the caller, which was the only way before
    public void Password_With_Comma_Is_Quoted(string password)
    {
        var plan = Plan(MsDeployProvider.IisApp("s").WithCredentials("u", new Secret("PW", password)));

        Assert.Equal("-dest:iisApp=s,userName=u,password='p,w',authType=Basic", plan.Arguments[2]);
    }

    [Theory]
    [InlineData("'System.Web, Version=2.0.0.0'")] // quoted by the caller, as Microsoft's documentation shows
    [InlineData("'C:\\a,b'")]
    [InlineData("a'b'c")]
    public void Paired_Single_Quotes_Are_Left_As_Written(string value)
    {
        var plan = Plan(MsDeployProvider.Custom("gacAssembly", value));

        Assert.Equal($"-dest:gacAssembly={value}", string.Join(' ', plan.Arguments.Skip(2)));
    }

    // ---- What cannot be written ----

    [Theory]
    [InlineData("C:\\a\"b", "double quote")]
    [InlineData("\"C:\\a b\"", "double quote")]
    [InlineData("C:\\it's", "unpaired single quote")]
    [InlineData("C:\\it's here", "unpaired single quote")]
    [InlineData("C:\\a 'b' c", "both a single quote")]
    [InlineData("C:\\a  b", "two spaces in a row")]
    [InlineData("C:\\a\tb", "whitespace other than a plain space")]
    [InlineData("C:\\a\nb", "whitespace other than a plain space")]
    [InlineData("C:\\a\u00a0b", "whitespace other than a plain space")]
    public void Unwritable_Value_Is_Refused_By_Setting_Name(string value, string why)
    {
        foreach (var (message, setting) in new[]
        {
            (Refusal(MsDeployProvider.ContentPath(value)), "Destination contentPath"),
            (Refusal(MsDeployProvider.IisApp("s").WithComputerName(value)), "Destination computerName"),
            (Refusal(MsDeployProvider.IisApp("s") with { UserName = value }), "Destination userName"),
            (Refusal(MsDeployProvider.IisApp("s").WithExtraSetting($"k={value}")), "Destination extra setting 'k'"),
            (Refusal(MsDeployProvider.IisApp("s"), s => s.AddSkipRule(MsDeploySkipRule.FilePath(value))), "Skip rule absolutePath"),
        })
        {
            Assert.StartsWith(setting, message);
            Assert.Contains(why, message);
            Assert.DoesNotContain(value, message);
        }
    }

    [Theory]
    [InlineData("hunter 2")]
    [InlineData("hunter\"2")]
    [InlineData("hunter'2")]
    [InlineData("hunter\t2")]
    public void Unwritable_Password_Is_Refused_Without_Showing_It(string password)
    {
        var message = Refusal(MsDeployProvider.IisApp("s").WithCredentials("u", new Secret("PW", password)));

        Assert.StartsWith("Destination password contains", message);
        Assert.DoesNotContain("hunter", message);
    }

    [Fact]
    public void Extra_Setting_With_Space_And_Comma_Is_Ambiguous_And_Refused()
    {
        Assert.Contains("space and a comma", Refusal(MsDeployProvider.IisApp("s").WithExtraSetting("a=1,b=c d")));
        Assert.Equal("-dest:iisApp=s,a=1,b=2", Plan(MsDeployProvider.IisApp("s").WithExtraSetting("a=1,b=2")).Arguments[2]);
        Assert.Equal("-dest:iisApp=s,flag", Plan(MsDeployProvider.IisApp("s").WithExtraSetting("flag")).Arguments[2]);
    }

    [Fact]
    public void Names_With_Whitespace_Or_Quotes_Are_Refused()
    {
        Assert.StartsWith("Destination provider kind", Refusal(MsDeployProvider.Custom("content Path", "x")));
        Assert.StartsWith("DisableLinks entry", Refusal(MsDeployProvider.IisApp("s"), s => s.AddDisableLink("App Pool")));
        Assert.StartsWith("EnableLinks entry", Refusal(MsDeployProvider.IisApp("s"), s => s.AddEnableLink("App\"Pool")));
        Assert.StartsWith("Destination extra setting", Refusal(MsDeployProvider.IisApp("s").WithExtraSetting("a b=c")));
    }

    [Fact]
    public void Argument_With_A_Space_Outside_Quotes_Is_Refused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MsDeployCommandLine.ToElements("-dest:iisApp=a b").ToList());
        Assert.StartsWith("-dest contains a space outside quotes", ex.Message);
    }

    // ---- What a child process receives ----

    [WindowsFact]
    public void Child_Process_Receives_The_Quotes_Around_The_Value()
    {
        var plan = Plan(
            MsDeployProvider.IisApp("Default Web Site/MyApp").WithExtraSetting("prefetch=a b"),
            s => s.AddSkipRule(MsDeploySkipRule.DirPath(@"\\My Logs$")).SetVerbose());

        // cmd's echo prints the rest of its own command line as it is, quotes included.
        var result = Run(plan with
        {
            Executable = Environment.GetEnvironmentVariable("ComSpec")!,
            Arguments = ["/d", "/c", "echo", .. plan.Arguments],
        });

        Assert.Equal(
            "-verb:sync -source:contentPath=publish -dest:iisApp='Default Web Site/MyApp',prefetch='a b' "
            + @"-skip:objectName=dirPath,absolutePath='\\My Logs$' -verbose",
            result.StdoutText.Trim());
    }

    // ---- The real msdeploy.exe: local folders only, and sync only with -whatif ----

    private static (string Source, string Destination) Folders()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "msdeploy scratch", Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "src dir");
        var destination = Path.Combine(root, "dst dir");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(source, "a file.txt"), "x");
        return (source, destination);
    }

    [MsDeployFact]
    public void Real_Dump_Reads_A_Path_With_Spaces()
    {
        var (source, _) = Folders();

        var result = Run(MsDeploy.Dump(MsDeployFactAttribute.Tool, s => s.SetSource(MsDeployProvider.ContentPath(source))));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(Path.Combine(source, "a file.txt"), result.StdoutText);
    }

    [MsDeployFact]
    public void Real_Sync_Reads_Paths_With_Spaces()
    {
        var (source, destination) = Folders();

        var result = Run(MsDeploy.Sync(MsDeployFactAttribute.Tool, s => s
            .SetSource(MsDeployProvider.ContentPath(source).WithExtraSetting("includeAcls=false"))
            .SetDestination(MsDeployProvider.ContentPath(destination))
            .SetWhatIf()));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"({Path.Combine(destination, "a file.txt")})", result.StdoutText);
        Assert.Empty(Directory.GetFiles(destination));
    }

    [MsDeployFact]
    public void Real_Sync_Applies_A_Skip_Rule_With_A_Space()
    {
        var (source, destination) = Folders();

        var result = Run(MsDeploy.Sync(MsDeployFactAttribute.Tool, s => s
            .SetSource(MsDeployProvider.ContentPath(source))
            .SetDestination(MsDeployProvider.ContentPath(destination))
            .AddSkipRule(MsDeploySkipRule.FilePath(@"\\a file\.txt$"))
            .SetWhatIf()));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("(0 added", result.StdoutText);
    }

    [MsDeployFact]
    public void Real_Help_Accepts_Every_Argument_Of_A_Remote_Sync()
    {
        // With -help msdeploy reads the whole command line and does nothing else.
        var plan = MsDeploy.Sync(MsDeployFactAttribute.Tool, s => s
            .SetSource(MsDeployProvider.Package(@"C:\a b\app.zip"))
            .SetDestination(MsDeployProvider.IisApp("Default Web Site/MyApp")
                .WithComputerName("https://web1.example.invalid:8172/msdeploy.axd?site=Default Web Site")
                .WithCredentials("deploy bot", new Secret("PW", "p,w")))
            .SetWhatIf());

        var result = Run(plan with { Arguments = ["-help", .. plan.Arguments] });

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Error", result.StdoutText + result.StderrText);
    }
}

internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only.";
    }
}

/// <summary>Runs where Web Deploy is installed in its default folder, and is skipped elsewhere.</summary>
internal sealed class MsDeployFactAttribute : FactAttribute
{
    private static readonly string ExePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "IIS", "Microsoft Web Deploy V3", "msdeploy.exe");

    public MsDeployFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(ExePath)) Skip = "msdeploy.exe is not installed.";
    }

    public static Tool Tool => new(AbsolutePath.Create(ExePath));
}
