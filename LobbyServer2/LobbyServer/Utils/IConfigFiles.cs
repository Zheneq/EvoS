using System;

namespace CentralServer.LobbyServer.Utils;

// The lobby's config files: read, and watched for changes. What a config that reloads when its file changes is built
// on (ReloadableConfig<T>). Paths are relative to the config directory.
public interface IConfigFiles
{
    // The file's text, or null if there is no such file. A file that is still being written is read again a few times
    // before the error is thrown.
    string ReadText(string path);

    // Calls onChanged after the file changed: written, created, deleted or renamed. A burst of changes, as an editor
    // makes when it saves, makes one call. Calls come on a thread of their own and may overlap; one that throws is
    // logged. Disposing the result stops the calls.
    IDisposable Watch(string path, Action onChanged);
}
