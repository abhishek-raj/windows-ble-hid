namespace BleHid.Core.Tests;

internal static class TestFiles
{
    /// <summary>
    /// Deletes a file a settings watcher was watching. Disposing the watcher stops new
    /// notifications, but one already running on the thread pool can still be reading the file,
    /// and Windows refuses to delete a file that is open, so retry briefly instead of failing.
    /// </summary>
    public static void DeleteWatched(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(20);
            }
        }
    }
}
