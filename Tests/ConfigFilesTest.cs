using CentralServer.LobbyServer.Utils;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="ConfigFiles"/> on a temporary directory of their own, with real file system watchers. A change
/// is waited for (a call comes after the debounce delay, 250 ms), and so is the quiet after it, long enough for a call
/// that should not come.
/// </summary>
public class ConfigFilesTest : EvosTest, IDisposable
{
    private const string FileName = "test.yaml";

    // Longer than the debounce delay, with room for the watcher's events to arrive
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(750);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evos-config-test", Guid.NewGuid().ToString("N"));
    private readonly ConfigFiles _files;
    private int _calls;

    public ConfigFilesTest(ITestOutputHelper output) : base(output)
    {
        Directory.CreateDirectory(_directory);
        _files = new ConfigFiles(_directory);
    }

    public new void Dispose()
    {
        _files.Dispose();
        try
        {
            Directory.Delete(_directory, true);
        }
        catch (IOException)
        {
            // Left for the system to clean up
        }
        base.Dispose();
    }

    private string PathOf(string fileName) => Path.Combine(_directory, fileName);

    private int Calls => Volatile.Read(ref _calls);

    private void Count() => Interlocked.Increment(ref _calls);

    private void WaitForCalls(int count)
    {
        Assert.True(SpinWait.SpinUntil(() => Calls >= count, TimeSpan.FromSeconds(5)), $"{Calls} calls, waited for {count}");
    }

    [Fact]
    public void ReadText_ReadsTheFile()
    {
        File.WriteAllText(PathOf(FileName), "Value: 5");

        Assert.Equal("Value: 5", _files.ReadText(FileName));
    }

    [Fact]
    public void ReadText_NoFile_Null()
    {
        Assert.Null(_files.ReadText(FileName));
        Assert.Null(_files.ReadText(Path.Combine("missing", FileName)));
    }

    // As when a change is reported while the editor still has the file open
    [Fact]
    public void ReadText_FileHeldByItsWriter_ReadWhenReleased()
    {
        File.WriteAllText(PathOf(FileName), "Value: 5");
        FileStream held = new(PathOf(FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Task release = Task.Run(() =>
        {
            Thread.Sleep(150);
            held.Dispose();
        });

        string? text = _files.ReadText(FileName);

        release.Wait();
        Assert.Equal("Value: 5", text);
    }

    // An editor's save fires several events
    [Fact]
    public void Watch_Written_OneCallForABurst()
    {
        File.WriteAllText(PathOf(FileName), "Value: 1");
        using IDisposable watch = _files.Watch(FileName, Count);

        File.WriteAllText(PathOf(FileName), "Value: 2");
        File.WriteAllText(PathOf(FileName), "Value: 3");
        File.WriteAllText(PathOf(FileName), "Value: 4");
        WaitForCalls(1);
        Thread.Sleep(Quiet);

        Assert.Equal(1, Calls);
    }

    // Editors that save to a temporary file and rename it over the original
    [Fact]
    public void Watch_ReplacedByRename_Called()
    {
        File.WriteAllText(PathOf(FileName), "Value: 1");
        using IDisposable watch = _files.Watch(FileName, Count);

        File.WriteAllText(PathOf("test.yaml.tmp"), "Value: 2");
        File.Move(PathOf("test.yaml.tmp"), PathOf(FileName), overwrite: true);

        WaitForCalls(1);
    }

    [Fact]
    public void Watch_Created_Called()
    {
        using IDisposable watch = _files.Watch(FileName, Count);

        File.WriteAllText(PathOf(FileName), "Value: 1");

        WaitForCalls(1);
    }

    [Fact]
    public void Watch_OtherFileWritten_NotCalled()
    {
        using IDisposable watch = _files.Watch(FileName, Count);

        File.WriteAllText(PathOf("other.yaml"), "Value: 1");
        Thread.Sleep(Quiet);

        Assert.Equal(0, Calls);
    }

    [Fact]
    public void Watch_Disposed_NotCalled()
    {
        File.WriteAllText(PathOf(FileName), "Value: 1");
        IDisposable watch = _files.Watch(FileName, Count);

        watch.Dispose();
        File.WriteAllText(PathOf(FileName), "Value: 2");
        Thread.Sleep(Quiet);

        Assert.Equal(0, Calls);
    }

    [Fact]
    public void Dispose_StopsEveryWatch()
    {
        File.WriteAllText(PathOf(FileName), "Value: 1");
        File.WriteAllText(PathOf("other.yaml"), "Value: 1");
        _files.Watch(FileName, Count);
        _files.Watch("other.yaml", Count);

        _files.Dispose();
        File.WriteAllText(PathOf(FileName), "Value: 2");
        File.WriteAllText(PathOf("other.yaml"), "Value: 2");
        Thread.Sleep(Quiet);

        Assert.Equal(0, Calls);
    }

    // A call that throws is logged, and the next change is still reported
    [Fact]
    public void Watch_CallThrows_NextChangeStillCalled()
    {
        File.WriteAllText(PathOf(FileName), "Value: 1");
        using IDisposable watch = _files.Watch(FileName, () =>
        {
            Count();
            throw new InvalidOperationException("reload failed");
        });

        File.WriteAllText(PathOf(FileName), "Value: 2");
        WaitForCalls(1);
        Thread.Sleep(Quiet);
        File.WriteAllText(PathOf(FileName), "Value: 3");

        WaitForCalls(2);
    }
}
