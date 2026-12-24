using Microsoft.ML.OnnxRuntime;
using System.Runtime.InteropServices;
using SealInspection.Contracts;

namespace SealInspection.DeepLearning;

public sealed partial class OnnxSegmentation
{
    private readonly bool halfInput;
    private InputBuffer? cachedInput;

    private static bool IsFloatingTensor(NodeMetadata node) =>
        node.IsTensor && (node.ElementType == typeof(float) || node.ElementType == typeof(Float16));

    // Read each output in its own native precision. Only convert elements used by postprocessing.
    private readonly ref struct FloatValues
    {
        private readonly ReadOnlySpan<float> singles;
        private readonly ReadOnlySpan<Float16> halves;

        public FloatValues(OrtValue value, NodeMetadata metadata)
        {
            if (metadata.ElementType == typeof(Float16))
                halves = value.GetTensorDataAsSpan<Float16>();
            else
                singles = value.GetTensorDataAsSpan<float>();
        }

        public float this[int i] => halves.IsEmpty ? singles[i] : (float)halves[i];
    }

    private sealed class InputBuffer(int length, bool half)
    {
        public readonly float[]? Singles = half ? null : GC.AllocateUninitializedArray<float>(length);
        public readonly Float16[]? Halves = half ? GC.AllocateUninitializedArray<Float16>(length) : null;
        public (int Width, int Height) ContentSize;
    }

    private IDisposableReadOnlyCollection<OrtValue> RunModel(ImageRgb image, int left, int top, int right,
        int bottom, int rw, int rh, int dx, int dy, string[] outputNames, CancellationToken token)
    {
        int iw = contract.InputWidth, ih = contract.InputHeight;
        // Take exclusive ownership until synchronous Run returns and the input is unpinned.
        var buffer = Interlocked.Exchange(ref cachedInput, null) ?? new InputBuffer(3 * iw * ih, halfInput);
        try
        {
            bool pad = buffer.ContentSize != (rw, rh) && (rw != iw || rh != ih);
            buffer.ContentSize = (rw, rh);
            if (buffer.Halves is { } fp16)
            {
                // Both types store IEEE binary16. Write directly into the buffer pinned by ORT.
                var pixels = MemoryMarshal.Cast<Float16, Half>(fp16.AsSpan());
                if (pad) pixels.Fill((Half)(114f / 255));
                Resize(image, left, top, right, bottom, rw, rh, dx, dy, token, pixels);
            }
            else
            {
                var pixels = buffer.Singles!.AsSpan();
                if (pad) pixels.Fill(114f / 255);
                Resize(image, left, top, right, bottom, rw, rh, dx, dy, token, pixels);
            }

            long[] shape = [1, 3, ih, iw];
            using var tensor = buffer.Halves != null
                ? OrtValue.CreateTensorValueFromMemory(buffer.Halves, shape)
                : OrtValue.CreateTensorValueFromMemory(buffer.Singles!, shape);
            using var run = new RunOptions();
            using var registration = token.Register(() => run.Terminate = true);
            token.ThrowIfCancellationRequested();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var outputs = session.Run(run, new Dictionary<string, OrtValue> { [inputName] = tensor }, outputNames);
            LastInferenceMs = timer.Elapsed.TotalMilliseconds;
            return outputs;
        }
        finally { Interlocked.CompareExchange(ref cachedInput, buffer, null); }
    }

    private static class RgbLookup<T> where T : unmanaged, System.Numerics.IFloatingPointIeee754<T>
    {
        public static readonly T[] Values = Enumerable.Range(0, 256)
            .Select(v => T.CreateTruncating((float)(v / 255d))).ToArray();
    }
}