using AiVisionStudio.Algorithm;
using OpenCvSharp;

namespace AiVisionStudio.Services;

internal static class ImageSaveScale
{
    public static int ReadDivisor(ParamBag parameters, bool? passed = null)
    {
        string key = passed switch { true => "OK Save Scale", false => "NG Save Scale", null => "Save Scale" };
        return parameters.Str(key, "原图") switch
        {
            "原图" => 1,
            "1/2" => 2,
            "1/4" => 4,
            "1/8" => 8,
            _ => throw new ArgumentException("存图比例应为原图、1/2、1/4 或 1/8")
        };
    }

    // The caller owns only the thumbnail. Never resize the live inspection frame in place.
    public static Mat CreateThumbnail(Mat image, int divisor)
    {
        if (divisor == 1) return null;
        var size = new Size(Math.Max(1, image.Width / divisor), Math.Max(1, image.Height / divisor));
        var thumbnail = new Mat();
        try
        {
            Cv2.Resize(image, thumbnail, size, 0, 0, InterpolationFlags.Area);
            return thumbnail;
        }
        catch { thumbnail.Dispose(); throw; }
    }
}
