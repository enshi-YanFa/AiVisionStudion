namespace AiVisionStudio.Models;

/// <summary>日志一行。</summary>
public class LogEntry
{
    public long Sequence { get; set; }
    public DateTime Timestamp { get; set; }=DateTime.Now;
    private string _time;
    public string Time { get=>_time??Timestamp.ToString("HH:mm:ss.fff"); set=>_time=value; }
    public string Level { get; set; } = "info";
    public string Message { get; set; } = "";
    public bool IsError => Level == "error";
}
