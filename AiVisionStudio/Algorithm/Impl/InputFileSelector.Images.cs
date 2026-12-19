using System.IO;
using System.Security.Cryptography;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class InputFileSelector
{
    // One owner per loader and parallel target. Only the owner changes the cursor
    // or takes ownership of a decoded Mat. Background work sees just a file path.
    internal sealed class ImageSequence : IDisposable
    {
        private string directory, filter;
        private DateTime modified;
        private long scannedAt;
        private string[] files = [];
        private string pendingPath;
        private Task<DecodedImage> pending;
        private sealed record DecodedImage(long Size, byte[] Hash, Mat Image);

        public Selection Select(string folder, string pattern, string[] extensions, string key,
            string previous, CancellationToken token)
        {
            var stamp = Directory.GetLastWriteTimeUtc(folder);
            // Periodically reconcile even on shares with coarse directory timestamps.
            if (folder != directory || pattern != filter || stamp != modified ||
                files.Length == 0 || Environment.TickCount64 - scannedAt >= 2000)
                Refresh(folder, pattern, extensions, stamp, token);

            int next = NextIndex(previous);
            if (!File.Exists(files[next]))
            {
                Refresh(folder, pattern, extensions, Directory.GetLastWriteTimeUtc(folder), token);
                next = NextIndex(previous);
            }
            return new(files[next], key, next, files.Length, next == 0 &&
                string.Equals(previous, files[^1], StringComparison.OrdinalIgnoreCase), this);
        }

        private void Refresh(string folder, string pattern, string[] extensions, DateTime stamp, CancellationToken token)
        {
            var patterns = pattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var supported = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
            var paths = new List<string>();
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                token.ThrowIfCancellationRequested();
                if (supported.Contains(Path.GetExtension(path)) && MatchesFilter(Path.GetFileName(path), patterns))
                    paths.Add(path);
            }
            if (paths.Count == 0)
                throw new FileNotFoundException("目录内没有可读取的文件（" + string.Join("、", extensions) + "）：" + folder);
            paths.Sort(CompareFiles);
            files = paths.ToArray();
            directory = folder;
            filter = pattern;
            modified = stamp;
            scannedAt = Environment.TickCount64;
        }

        private int NextIndex(string previous)
        {
            if (previous == null) return 0;
            int index = Array.BinarySearch(files, previous, StringComparer.OrdinalIgnoreCase);
            if (index < 0) return 0;
            while (index > 0 && string.Equals(files[index - 1], previous, StringComparison.OrdinalIgnoreCase))
                index--;
            return (index + 1) % files.Length;
        }

        public void PrefetchNext(int index)
        {
            var path = files[(index + 1) % files.Length];
            pendingPath = path;
            pending = Task.Run(() => Decode(path));
        }

        private static DecodedImage Decode(string path)
        {
            try
            {
                // Hash and decode the same snapshot even if the producer replaces the file.
                var bytes = File.ReadAllBytes(path);
                return new DecodedImage(bytes.LongLength, SHA256.HashData(bytes),
                    Cv2.ImDecode(bytes, ImreadModes.Unchanged));
            }
            catch (Exception)
            {
                // A speculative failure must not advance the sequence. The normal
                // loader retries and applies Skip Failed File when actually selected.
                return null;
            }
        }

        public Mat Take(string path, CancellationToken token)
        {
            if (pending == null) return null;
            if (pendingPath != path)
            {
                DiscardPending();
                return null;
            }
            var result = pending.WaitAsync(token).GetAwaiter().GetResult();
            pending = null;
            if (result == null) return null;
            try
            {
                // An overwrite can preserve both length and last-write time.
                using var file = File.OpenRead(path);
                if (file.Length == result.Size && !result.Image.Empty() &&
                    SHA256.HashData(file).AsSpan().SequenceEqual(result.Hash))
                    return result.Image;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            result.Image.Dispose();
            return null;
        }

        public void Dispose() => DiscardPending();

        private void DiscardPending()
        {
            if (pending == null) return;
            _ = pending.ContinueWith(task => task.Result?.Image.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
            pending = null;
        }
    }
}
