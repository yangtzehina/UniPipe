using System.Text.Json;
using UniCli.Protocol;

namespace UniCli.Client.Tests;

/// <summary>
/// Routing rules for picking which editor a command reaches.
///
/// The rule these mostly defend is that ambiguity is refused rather than guessed: silently
/// choosing one of two editors named MyGame would send writes into a project the caller never
/// named, and nothing downstream would notice.
/// </summary>
public class ProjectResolverMatchTests
{
    private static InstanceEntry Entry(
        string name, string path, InstanceState state = InstanceState.Ready)
    {
        return new InstanceEntry(
            new InstanceRecord
            {
                projectName = name,
                projectPath = path,
                pipeName = "unicli-" + name.ToLowerInvariant(),
                unityVersion = "2022.3.62f3",
                pid = 1234
            },
            state);
    }

    [Fact]
    public void NoSelector_WithASingleEditor_PicksIt()
    {
        var result = ProjectResolver.Match(null, new[] { Entry("Game", "/work/Game") });

        Assert.True(result.IsSuccess);
        Assert.Equal("/work/Game", result.SuccessValue);
    }

    [Fact]
    public void NoSelector_WithTwoEditors_RefusesAndNamesBoth()
    {
        var result = ProjectResolver.Match(
            null, new[] { Entry("Game", "/work/Game"), Entry("Tools", "/work/Tools") });

        Assert.True(result.IsError);
        Assert.Contains("/work/Game", result.ErrorValue);
        Assert.Contains("/work/Tools", result.ErrorValue);
    }

    [Fact]
    public void NoSelector_WithNoEditors_SaysHowToNameOne()
    {
        var result = ProjectResolver.Match(null, System.Array.Empty<InstanceEntry>());

        Assert.True(result.IsError);
        Assert.Contains("UNICLI_PROJECT", result.ErrorValue);
    }

    [Fact]
    public void SelectorMatchesByName_IgnoringCase()
    {
        var result = ProjectResolver.Match(
            "game", new[] { Entry("Game", "/work/Game"), Entry("Tools", "/work/Tools") });

        Assert.True(result.IsSuccess);
        Assert.Equal("/work/Game", result.SuccessValue);
    }

    [Fact]
    public void SameNameInTwoPlaces_IsRefusedWithBothPaths()
    {
        var result = ProjectResolver.Match(
            "Game", new[] { Entry("Game", "/work/a/Game"), Entry("Game", "/work/b/Game") });

        Assert.True(result.IsError);
        Assert.Contains("/work/a/Game", result.ErrorValue);
        Assert.Contains("/work/b/Game", result.ErrorValue);
    }

    [Fact]
    public void AParentSegment_DisambiguatesSameNamedProjects()
    {
        var result = ProjectResolver.Match(
            "b/Game", new[] { Entry("Game", "/work/a/Game"), Entry("Game", "/work/b/Game") });

        Assert.True(result.IsSuccess);
        Assert.Equal("/work/b/Game", result.SuccessValue);
    }

    [Fact]
    public void APartialSegmentIsNotAMatch()
    {
        // "ame" must not match "Game": suffix matching is by path segment, or a caller could
        // land on a project whose name merely ends the same way.
        var result = ProjectResolver.Match("ame", new[] { Entry("Game", "/work/Game") });

        Assert.True(result.IsError);
    }

    [Fact]
    public void TheFullPathMatches()
    {
        var result = ProjectResolver.Match("/work/Game", new[] { Entry("Game", "/work/Game") });

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void StaleRecordsAreNotCandidates()
    {
        var result = ProjectResolver.Match(
            null,
            new[]
            {
                Entry("Gone", "/work/Gone", InstanceState.Stale),
                Entry("Game", "/work/Game")
            });

        Assert.True(result.IsSuccess);
        Assert.Equal("/work/Game", result.SuccessValue);
    }

    [Fact]
    public void AReloadingEditorIsStillTheRightTarget()
    {
        // Reloading is temporary. Refusing to route to it would make every recompile look like
        // the editor had disappeared.
        var result = ProjectResolver.Match(
            null, new[] { Entry("Game", "/work/Game", InstanceState.Reloading) });

        Assert.True(result.IsSuccess);
        Assert.Equal("/work/Game", result.SuccessValue);
    }

    [Fact]
    public void AnUnknownName_ListsWhatIsRunning()
    {
        var result = ProjectResolver.Match("Nope", new[] { Entry("Game", "/work/Game") });

        Assert.True(result.IsError);
        Assert.Contains("Game", result.ErrorValue);
    }

    [Fact]
    public void ATrailingSlashDoesNotBreakMatching()
    {
        var result = ProjectResolver.Match("/work/Game/", new[] { Entry("Game", "/work/Game") });

        Assert.True(result.IsSuccess);
    }
}

/// <summary>
/// Reading the registry. Records outlive the editors that wrote them, and a record can be caught
/// mid-write, so the reader has to survive whatever it finds on disk.
/// </summary>
[Collection("UnicliHome")]
public class InstanceDirectoryReadTests : System.IDisposable
{
    private readonly string _home;
    private readonly string? _previousHome;

    public InstanceDirectoryReadTests()
    {
        _previousHome = System.Environment.GetEnvironmentVariable(InstanceRegistry.HomeVariable);
        _home = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "unicli-tests-" + System.Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(_home, "instances"));
        System.Environment.SetEnvironmentVariable(InstanceRegistry.HomeVariable, _home);
    }

    public void Dispose()
    {
        System.Environment.SetEnvironmentVariable(InstanceRegistry.HomeVariable, _previousHome);
        try { System.IO.Directory.Delete(_home, recursive: true); }
        catch (System.IO.IOException) { }
    }

    private void WriteRecord(string pipeName, string name, string path)
    {
        var record = new InstanceRecord
        {
            pipeName = pipeName,
            projectName = name,
            projectPath = path,
            unityVersion = "2022.3.62f3",
            pid = 4321,
            startedAt = 1700000000000,
            serverVersion = "0.11.1"
        };

        System.IO.File.WriteAllText(
            InstanceRegistry.GetRecordPath(pipeName),
            JsonSerializer.Serialize(record, ProtocolJsonContext.Default.InstanceRecord));
    }

    [Fact]
    public void HomeVariableRedirectsTheRegistry()
    {
        Assert.StartsWith(_home, InstanceRegistry.GetDirectory());
    }

    [Fact]
    public void RecordsAreReadBack()
    {
        WriteRecord("unicli-aaaaaaaa", "Game", "/work/Game");

        var records = InstanceDirectory.ReadAll();

        Assert.Single(records);
        Assert.Equal("Game", records[0].projectName);
        Assert.Equal("/work/Game", records[0].projectPath);
    }

    [Fact]
    public void MalformedRecordsAreSkipped_NotFatal()
    {
        // A record caught mid-write must not take the whole listing down with it.
        WriteRecord("unicli-aaaaaaaa", "Game", "/work/Game");
        System.IO.File.WriteAllText(
            InstanceRegistry.GetRecordPath("unicli-bbbbbbbb"), "{ this is not json");

        var records = InstanceDirectory.ReadAll();

        Assert.Single(records);
        Assert.Equal("Game", records[0].projectName);
    }

    [Fact]
    public void RecordsMissingTheirIdentityAreSkipped()
    {
        System.IO.File.WriteAllText(
            InstanceRegistry.GetRecordPath("unicli-cccccccc"), "{\"projectName\":\"Half\"}");

        Assert.Empty(InstanceDirectory.ReadAll());
    }

    [Fact]
    public void ListingIsOrderedByName()
    {
        WriteRecord("unicli-aaaaaaaa", "Zebra", "/work/Zebra");
        WriteRecord("unicli-bbbbbbbb", "Apple", "/work/Apple");

        var records = InstanceDirectory.ReadAll();

        Assert.Equal(new[] { "Apple", "Zebra" }, records.Select(r => r.projectName).ToArray());
    }

    [Fact]
    public void AnAbsentRegistryIsEmpty_NotAnError()
    {
        System.IO.Directory.Delete(System.IO.Path.Combine(_home, "instances"), recursive: true);

        Assert.Empty(InstanceDirectory.ReadAll());
    }

    [Fact]
    public void PruningRemovesOnlyStaleRecords()
    {
        WriteRecord("unicli-aaaaaaaa", "Gone", "/work/Gone");
        WriteRecord("unicli-bbbbbbbb", "Live", "/work/Live");

        var records = InstanceDirectory.ReadAll();
        var entries = records.Select(r => new InstanceEntry(
            r,
            r.projectName == "Gone" ? InstanceState.Stale : InstanceState.Reloading)).ToList();

        var pruned = InstanceDirectory.PruneStale(entries);

        Assert.Equal(1, pruned);
        Assert.Single(InstanceDirectory.ReadAll());
        Assert.Equal("Live", InstanceDirectory.ReadAll()[0].projectName);
    }
}

/// <summary>
/// How a record's liveness is decided.
///
/// The pipe decides, not the recorded pid. Measured on 2022.3 with parallel import on: an asset
/// import worker wrote its own pid into a live editor's record, and when the worker exited a
/// pid-first check pruned an editor that was still serving. These pin the order.
/// </summary>
[Collection("UnicliHome")]
public class InstanceProbeTests : System.IDisposable
{
    // Nothing runs with this pid: GetProcessById throws for it, which reads as "not alive".
    private const int DeadPid = 2_000_000_000;

    private readonly string _home;
    private readonly string? _previousHome;
    private readonly System.Threading.CancellationTokenSource _stop = new();

    public InstanceProbeTests()
    {
        _previousHome = System.Environment.GetEnvironmentVariable(InstanceRegistry.HomeVariable);
        _home = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "unicli-probe-" + System.Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(_home, "instances"));
        System.Environment.SetEnvironmentVariable(InstanceRegistry.HomeVariable, _home);
    }

    public void Dispose()
    {
        _stop.Cancel();
        System.Environment.SetEnvironmentVariable(InstanceRegistry.HomeVariable, _previousHome);
        try { System.IO.Directory.Delete(_home, recursive: true); }
        catch (System.IO.IOException) { }
    }

    // Short: macOS puts the pipe's socket under a long temp path, and Unix socket paths are capped.
    private static string NewPipeName() => "uct" + System.Guid.NewGuid().ToString("n").Substring(0, 8);

    private static InstanceRecord Record(string pipeName, int pid) => new()
    {
        pipeName = pipeName,
        projectName = "Game",
        projectPath = "/work/Game",
        unityVersion = "2022.3.62f3",
        pid = pid
    };

    /// <summary>Answers the handshake the way the editor's server does, and nothing more.</summary>
    private void ServeHandshakes(string pipeName)
    {
        var token = _stop.Token;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                using var server = new System.IO.Pipes.NamedPipeServerStream(
                    pipeName, System.IO.Pipes.PipeDirection.InOut,
                    System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances,
                    System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                try
                {
                    await server.WaitForConnectionAsync(token);
                    var request = new byte[ProtocolConstants.HandshakeSize];
                    var read = 0;
                    while (read < request.Length)
                    {
                        var n = await server.ReadAsync(request.AsMemory(read), token);
                        if (n == 0) break;
                        read += n;
                    }

                    var reply = ProtocolConstants.BuildHandshakeBuffer();
                    await server.WriteAsync(reply.AsMemory(), token);
                    await server.FlushAsync(token);
                }
                catch (System.OperationCanceledException) { return; }
                catch (System.IO.IOException) { }
            }
        }, token);
    }

    [Fact]
    public async Task ADeadPidWithAnAnsweringPipe_IsReady_AndIsNotPruned()
    {
        // Exactly the case measured: the record carries an exited worker's pid while the editor
        // behind the pipe is serving.
        var pipe = NewPipeName();
        ServeHandshakes(pipe);
        var record = Record(pipe, DeadPid);
        System.IO.File.WriteAllText(InstanceRegistry.GetRecordPath(pipe),
            JsonSerializer.Serialize(record, ProtocolJsonContext.Default.InstanceRecord));

        var entry = await InstanceDirectory.ProbeAsync(record);
        var pruned = InstanceDirectory.PruneStale(new[] { entry });

        Assert.Equal(InstanceState.Ready, entry.State);
        Assert.Equal(0, pruned);
        Assert.True(System.IO.File.Exists(InstanceRegistry.GetRecordPath(pipe)),
            "an editor that answers must never be deleted from the registry");
    }

    [Fact]
    public async Task ADeadPidWithASilentPipe_IsStale()
    {
        var entry = await InstanceDirectory.ProbeAsync(Record(NewPipeName(), DeadPid));

        Assert.Equal(InstanceState.Stale, entry.State);
    }

    [Fact]
    public async Task ALivePidWithASilentPipe_IsReloading_NotStale()
    {
        // A domain reload: the process is up, the server is being rebuilt. Waiting is the right
        // response, and pruning would be wrong.
        var pid = System.Environment.ProcessId;

        var entry = await InstanceDirectory.ProbeAsync(Record(NewPipeName(), pid));

        Assert.Equal(InstanceState.Reloading, entry.State);
    }
}
