using System.Security.Cryptography;
using System.Text;

namespace GlassWeather.Core.Storage;

internal static class AtomicFile
{
    internal static async Task WriteAsync(string file, string text, CancellationToken token)
    {
        var temp = file + ".tmp-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(text), token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            var delay = 20;
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temp, file, overwrite: true);
                    return;
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) == 17)
                {
                    File.Copy(temp, file, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 8 && (ex is UnauthorizedAccessException ||
                    ex is IOException io && (io.HResult & 0xffff) is 5 or 32 or 33))
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    delay = Math.Min(delay * 2, 250);
                }
            }
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
