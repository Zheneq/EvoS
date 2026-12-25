using EvoS.Framework.Network.Unity;

namespace Tests;

/// <summary>
/// Tests for <see cref="NetworkWriter"/> and <see cref="NetworkReader"/>, which the messages to and from the game servers
/// are written and read with.
/// </summary>
public class NetworkWriterTest
{
    [Theory]
    [InlineData("")]
    [InlineData("a game server")]
    [InlineData("Сервер ☃ 𝄞")]
    public void ReadsBackWhatWasWritten(string text)
    {
        NetworkWriter writer = new();
        writer.Write(text);
        writer.Write(-1234.5f);
        writer.Write(-1234.56789);
        writer.Write(text);

        NetworkReader reader = new(writer.ToArray());
        Assert.Equal(text, reader.ReadString());
        Assert.Equal(-1234.5f, reader.ReadSingle());
        Assert.Equal(-1234.56789, reader.ReadDouble());
        Assert.Equal(text, reader.ReadString());
    }

    // Each game server has a connection, and so a thread, of its own
    [Fact]
    public async Task SeveralThreadsWriteAndRead_NoMessageHasPartsOfAnother()
    {
        const int threads = 4;
        using Barrier start = new(threads);
        await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Factory.StartNew(
            () =>
            {
                string text = new((char)('a' + thread), 2000);
                float number = thread + 0.5f;
                start.SignalAndWait();
                for (int i = 0; i < 5000; i++)
                {
                    NetworkWriter writer = new();
                    writer.Write(text);
                    writer.Write(number);
                    NetworkReader reader = new(writer.ToArray());
                    Assert.Equal(text, reader.ReadString());
                    Assert.Equal(number, reader.ReadSingle());
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));
    }
}
