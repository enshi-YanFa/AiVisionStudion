#if HIK_MVS
using System.Diagnostics;
using System.IO;
using MvCameraControl;
using OpenCvSharp;

namespace AiVisionStudio.Services;

public static partial class HikMvsService
{
    /// <summary>
    /// 每条软触发流独占一个会话。由 CameraSlot 串行持有，失败、取消或重连时整条流一并作废。
    /// SDK 的主机收包时间不能证明曝光归属，部分机型的 TriggerIndex 也始终为 0。
    /// </summary>
    private sealed class SoftTriggerSession
    {
        private readonly string latch, value;
        private readonly int width, height;
        private readonly string selector;
        private long before, after;
        private uint? lastFrame;
        private int pending;
        private ulong? previousInBurst;

        public SoftTriggerSession(IDevice device, DeviceProfile profile)
        {
            var nodes = device.Parameters;
            selector = profile.TriggerSelector;
            // 部分相机只有 FrameBurstStart。仅在实际帧数回读为 1 时允许替代 FrameStart。
            if (selector == "FrameStart" && nodes.GetEnumValue("TriggerSelector", out var actual) == MvError.MV_OK &&
                actual?.CurEnumEntry?.Symbolic == "FrameBurstStart" && SingleFrameTrigger(device, "FrameBurstStart"))
                selector = "FrameBurstStart";
            VerifyMode(nodes);

            // 只锁存设备当前时间，不复位时钟、不打开 Chunk、不改动相机输出。
            foreach (var pair in new[] { ("GevTimestampControlLatch", "GevTimestampValue"),
                                         ("TimestampLatch", "TimestampLatchValue") })
            {
                if (nodes.SetCommandValue(pair.Item1) != MvError.MV_OK ||
                    nodes.GetIntValue(pair.Item2, out var ticks) != MvError.MV_OK || ticks?.CurValue is not > 0) continue;
                (latch, value) = pair;
                after = ticks.CurValue;
                break;
            }
            if (latch == null)
                throw new IOException("海康相机无法锁存设备时间，不能确认软触发图像归属。");

            if (nodes.GetEnumValue("PixelFormat", out var format) == MvError.MV_OK &&
                format?.CurEnumEntry?.Symbolic == "Mono8" &&
                nodes.GetIntValue("Width", out var w) == MvError.MV_OK &&
                nodes.GetIntValue("Height", out var h) == MvError.MV_OK &&
                w?.CurValue is > 0 and <= int.MaxValue && h?.CurValue is > 0 and <= int.MaxValue &&
                w.CurValue * h.CurValue <= int.MaxValue)
                (width, height) = ((int)w.CurValue, (int)h.CurValue);
        }

        private void VerifyMode(IParameters nodes)
        {
            Verify(nodes, "TriggerSelector", selector);
            Verify(nodes, "TriggerMode", "On");
            Verify(nodes, "TriggerSource", "Software");
        }

        private static void Verify(IParameters nodes, string key, string expected)
        {
            Check(nodes.GetEnumValue(key, out var actual), $"核验软触发 {key}");
            if (actual?.CurEnumEntry?.Symbolic != expected)
                throw new IOException($"海康相机未确认 {key}={expected}，无法确认软触发图像归属。");
        }

        public void Prepare(IDevice device)
        {
            if (pending != 0) throw new IOException("上一次海康软触发尚未结束，不能重复触发。");
            // 清除排队图像只能减少积压，迟到的传输仍需逐帧核对设备时间。
            Check(device.StreamGrabber.ClearImageBuffer(), "清理软触发前的缓存");
            Check(device.Parameters.SetCommandValue(latch), "锁存触发前的设备时间");
        }

        public void Trigger(IDevice device, bool reuseStream, int count = 1)
        {
            var nodes = device.Parameters;
            pending = count;
            previousInBurst = null;
            Check(nodes.SetCommandValue("TriggerSoftware"), "发送软件触发");
            // 上一次锁存值保持到下一条锁存命令。把两次读数移到发令后，与图像传输重叠。
            long previous = after;
            before = ReadLatched(nodes);
            Check(nodes.SetCommandValue(latch), "锁存触发后的设备时间");
            after = ReadLatched(nodes);
            if (before <= previous || after <= before)
                throw new IOException("海康设备时钟未推进或已回退，无法确认本次软触发图像归属。");
            // 防止设备重置等情况使原来的单次触发流悄然变成自由运行流。
            VerifyMode(nodes);
            if (reuseStream && !SingleFrameTrigger(device, selector))
                throw new IOException("海康相机已无法确认每次软触发只产生一帧，已停止复用取流。");
        }

        private long ReadLatched(IParameters nodes)
        {
            Check(nodes.GetIntValue(value, out var ticks), "读取软触发设备时间");
            return ticks?.CurValue ?? 0;
        }

        // 在相机曝光和传图期间准备独立的接收内存，绝不以预采集或复用上一张图来预热。
        public Mat PrepareDestination()
        {
            if (width == 0) return null;
            var destination = new Mat(height, width, MatType.CV_8UC1);
            try
            {
                FillMono8(destination, null);
                return destination;
            }
            catch
            {
                destination.Dispose();
                throw;
            }
        }

        // 仅处理本次分配的连续 Mono8 图像。按行分段，所有复制结束后才能归还 SDK 缓存。
        public static void FillMono8(Mat destination, Mat source)
        {
            int cols = destination.Cols, rows = destination.Rows;
            int parts = Math.Min(4, Math.Min(Environment.ProcessorCount, checked(rows * cols) / (4 * 1024 * 1024)));
            if (parts < 2)
            {
                if (source == null) destination.AsSpan<byte>().Clear();
                else source.CopyTo(destination);
                return;
            }
            Parallel.For(0, parts, part =>
            {
                int first = (int)((long)rows * part / parts) * cols;
                int end = (int)((long)rows * (part + 1) / parts) * cols;
                var dst = destination.AsSpan<byte>()[first..end];
                if (source == null) dst.Clear();
                else source.AsSpan<byte>()[first..end].CopyTo(dst);
            });
        }

        // 新取流的帧号可以从头开始。设备时钟仍须跨流推进。
        public void EndStream() => lastFrame = null;

        public IImage VerifyFrame(IFrameOut frame, long sentAt, long readyAt, int timeoutMs)
        {
            if (Stopwatch.GetElapsedTime(sentAt, readyAt).TotalMilliseconds >= timeoutMs)
                throw new TimeoutException($"海康软触发图像到达超时（{timeoutMs} ms），已丢弃迟到帧。");
            // 连拍仅首帧在软触发命令期间曝光。后续帧需要时间戳递增且帧号连续。
            if (pending <= 0 || frame == null || (previousInBurst is ulong previous
                ? frame.DevTimeStamp <= previous
                : frame.DevTimeStamp <= (ulong)before || frame.DevTimeStamp >= (ulong)after))
                throw new IOException("海康帧时间戳不在本次软触发区间内，已拒绝归属不明的图像。");
            if (lastFrame is uint last && frame.FrameNum != unchecked(last + 1) &&
                !(last is ushort.MaxValue or uint.MaxValue && frame.FrameNum == 1))
                throw new IOException($"海康软触发帧号不连续（{last} 到 {frame.FrameNum}），已拒绝本帧。");
            var image = frame.Image;
            if (frame.LostPacket != 0 || image == null || frame.FrameLen < image.ImageSize)
                throw new InvalidDataException($"海康软触发图像不完整（丢包 {frame.LostPacket}），已拒绝本帧。");
            if (width > 0 && (image.Width != width || image.Height != height || image.ImageSize != (ulong)width * (ulong)height ||
                image.PixelType != MvGvspPixelType.PixelType_Gvsp_Mono8))
                throw new InvalidDataException("海康软触发图像的尺寸或格式与连接时不一致，请重新连接。");
            lastFrame = frame.FrameNum;
            pending--;
            if (pending > 0) previousInBurst = frame.DevTimeStamp;
            return image;
        }
    }
}
#endif
