using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class InputFileSelector
{
    // One owner per loader and parallel target. Only the owner changes the pending task
    // or takes ownership of a decoded Mat. Background work sees just a file path.
    internal sealed class ImageSequence : IDisposable
    {
        // Share across loaders rather than retaining a 20 MP buffer on each pool thread.
        private static readonly ArrayPool<byte> Buffers = ArrayPool<byte>.Create(64 * 1024 * 1024, 2);
        private string pendingPath;
        private Task<DecodedImage> pending;
        private sealed record DecodedImage(long Size, byte[] Hash, Mat Image);

        public void PrefetchNext(string path)
        {
            pendingPath = path;
            pending = Task.Run(() => Decode(path));
        }

        private static DecodedImage Decode(string path)
        {
            byte[] buffer = null;
            try
            {
                // Speculation must not lock the producer's next file against replacement or removal.
                // Take checks the selected file again before publishing this decoded snapshot.
                int length;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan))
                {
                    long size = file.Length;
                    if (size <= 0 || size > Array.MaxLength) return null;
                    length = (int)size;
                    buffer = Buffers.Rent(length);
                    file.ReadExactly(buffer.AsSpan(0, length));
                }
                ReadOnlySpan<byte> bytes = buffer.AsSpan(0, length);
                return new DecodedImage(length, SHA256.HashData(bytes),
                    Cv2.ImDecode(bytes, ImreadModes.Unchanged));
            }
            catch (Exception)
            {
                // A speculative failure must not advance the sequence. The normal
                // loader retries and applies Skip Failed File when actually selected.
                return null;
            }
            finally
            {
                if (buffer != null) Buffers.Return(buffer);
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
