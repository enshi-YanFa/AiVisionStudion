using AiVisionStudio.Services;

internal static partial class Program
{
    private static void TestReplayImages(string file)
    {
        var profile = Ei400ReplayRecipe.Load(file);
        var map = new Dictionary<string,int>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var lane in profile.Lanes)
        {
            var areas = new List<int>();
            foreach (var path in lane.Files)
            {
                using var image = ReplayImage.Inspect(path);
                Check(image.Preview.Channels()==3, "Color preview");
                areas.Add(image.Largest);
                map[path] = image.Regions;
            }
            Console.WriteLine($"{lane.Source} {areas.Count} images, {areas.Count(v=>v>0)} flagged, areas > 0 at 25%, 50%, 75%: " +
                string.Join(", ", new[]{.25,.50,.75}.Select(p=>areas.Where(v=>v>0).Order().Skip((int)(areas.Count(v=>v>0)*p)).FirstOrDefault())));
        }
        Console.WriteLine($"Decoded and inspected all local inputs in {sw.Elapsed.TotalSeconds:F2}s.");
        var loop = new Ei400Replay(profile);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(95));
        int count=0;
        int ok=0, late=0;
        double max=0;
        long first=0, last=0;
        try
        {
            loop.Run(batch =>
            {
                long stamp = System.Diagnostics.Stopwatch.GetTimestamp();
                if (count==0) first=stamp;
                last=stamp;
                int mask=0;
                for (int k=0;k<4;k++)
                {
                    var list = profile.Lanes[k].Files;
                    string path=list[count%list.Length];
                    Check(batch.Images[k].Path==path && batch.Images[k].Regions==map[path], "mixed camera frames");
                    if (map[path]!=0) mask |= 1<<k;
                }
                ++count;
                if (mask==0) ++ok;
                Check(batch.Result.Part==count && batch.Result.CommandCount==count && batch.Result.NgMask==mask &&
                    batch.Result.Output==(mask==0 ? 6 : 7) && batch.Good==ok && batch.Rejected==count-ok,"decision vs image analysis");
                max=Math.Max(batch.BatchMs,max); late=batch.Overruns;
                if (count%100==0) Console.WriteLine($"{count} orders · {ok} OK · {count-ok} NG · {batch.Rate:F2}/min · largest batch {max:F2}ms · {late} overruns");
                if (count==400) stop.Cancel();
            },stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) {}
        double seconds=System.Diagnostics.Stopwatch.GetElapsedTime(first,last).TotalSeconds;
        Check(count==400 && ok>0 && ok<count,"replay batch or outcome missing");
        Console.WriteLine($"400 parts / 1600 inspected frames, observed {(count-1)*60/seconds:F2} parts/min. Every bitmask, outlet and acknowledgement matched.");
    }
}
