using CentralServer.LobbyServer.Utils;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="ReloadableConfig{T}"/> over <see cref="ConfigFiles"/> on a temporary directory of their own (the
/// constructor for tests, which <see cref="ReloadableConfig.ShutdownAll"/> does not stop), with a YAML config. A reload
/// is waited for by counting the parses.
/// </summary>
public class ReloadableConfigTest : EvosTest, IDisposable
{
    private const string FileName = "test.yaml";

    public sealed class TestConfig
    {
        public int Value = 1;
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evos-config-test", Guid.NewGuid().ToString("N"));
    private readonly ConfigFiles _files;
    private int _parses;

    public ReloadableConfigTest(ITestOutputHelper output) : base(output)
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

    private void Write(string text) => File.WriteAllText(Path.Combine(_directory, FileName), text);

    // Parses as the config does by default, counting
    private ReloadableConfig<TestConfig> NewConfig() => new(_files, FileName, text =>
    {
        Interlocked.Increment(ref _parses);
        return new YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<TestConfig>(text);
    });

    private void WaitForParses(int count)
    {
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _parses) >= count, TimeSpan.FromSeconds(5)),
            $"{_parses} parses, waited for {count}");
    }

    [Fact]
    public void Get_NoFile_Defaults()
    {
        Assert.Equal(1, NewConfig().Get().Value);
    }

    [Fact]
    public void Get_ReadsTheFile()
    {
        Write("Value: 5");

        Assert.Equal(5, NewConfig().Get().Value);
    }

    [Fact]
    public void FileChanged_Reloaded()
    {
        Write("Value: 5");
        ReloadableConfig<TestConfig> config = NewConfig();
        Assert.Equal(5, config.Get().Value);

        Write("Value: 6");

        Assert.True(SpinWait.SpinUntil(() => config.Get().Value == 6, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ChangedToInvalid_KeepsThePrevious()
    {
        Write("Value: 5");
        ReloadableConfig<TestConfig> config = NewConfig();
        Assert.Equal(5, config.Get().Value);

        Write("Value: [not a number");
        WaitForParses(2);

        Assert.Equal(5, config.Get().Value);
    }

    [Fact]
    public void FileDeleted_KeepsTheLast()
    {
        Write("Value: 5");
        ReloadableConfig<TestConfig> config = NewConfig();
        Assert.Equal(5, config.Get().Value);

        File.Delete(Path.Combine(_directory, FileName));
        Thread.Sleep(TimeSpan.FromMilliseconds(750));

        Assert.Equal(5, config.Get().Value);
    }
}
