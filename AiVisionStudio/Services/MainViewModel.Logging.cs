using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Threading;
using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

public sealed class RecentLogCollection : ObservableCollection<LogEntry>
{
    public const int Capacity=5000;
    internal void Append(IReadOnlyList<LogEntry> batch)
    {
        if(batch.Count==0)return;
        foreach(var entry in batch)Items.Add(entry);
        while(Items.Count>Capacity)Items.RemoveAt(0);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
    protected override void InsertItem(int index,LogEntry item)
    { base.InsertItem(index,item);while(Count>Capacity)RemoveAt(0); }
}

public partial class MainViewModel
{
    private readonly object _logGate=new();
    private readonly Queue<LogEntry> _pendingLogs=new();
    private long _logSequence;
    private int _droppedLogs;
    private bool _logScheduled;
    public RecentLogCollection Logs { get; }=new();

    private void Log(string message,bool isError=false)
    {
        var dispatcher=System.Windows.Application.Current?.Dispatcher;
        bool needsDispatch=dispatcher!=null&&!dispatcher.CheckAccess()&&!dispatcher.HasShutdownStarted;
        bool schedule=false;
        lock(_logGate)
        {
            if(_disposed)return;
            if(_pendingLogs.Count>=4096){_pendingLogs.Dequeue();_droppedLogs++;}
            _pendingLogs.Enqueue(new LogEntry{Sequence=++_logSequence,Timestamp=DateTime.Now,Level=isError?"error":"info",
                Message=message?.Length>16384?message[..16384]+"…（日志内容已截断）":message??""});
            if(needsDispatch&&!_logScheduled){_logScheduled=true;schedule=true;}
        }
        if(dispatcher==null||dispatcher.CheckAccess())FlushLogs();
        else if(schedule)dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(DrainLogs));
    }

    private void DrainLogs()
    {
        FlushLogs(256);
        var dispatcher=System.Windows.Application.Current?.Dispatcher;
        lock(_logGate)
            if(_pendingLogs.Count>0&&dispatcher!=null&&!dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(DrainLogs));
            else _logScheduled=false;
    }

    private void FlushLogs(int limit=int.MaxValue)
    {
        lock(_logGate)
        {
            var entries=new List<LogEntry>();
            // The bounded queue keeps the most recent diagnostics under sustained load.
            if(_droppedLogs>0)
            {
                var first=_pendingLogs.Peek();
                entries.Add(new LogEntry{Sequence=first.Sequence-1,Timestamp=first.Timestamp,Level="info",Message=$"日志过快，已省略 {_droppedLogs} 条较早记录；保留最近 {RecentLogCollection.Capacity} 条"});
                _droppedLogs=0;
            }
            while(entries.Count<limit&&_pendingLogs.TryDequeue(out var entry))entries.Add(entry);
            Logs.Append(entries);
        }
    }
    public void ClearLogs()
    { lock(_logGate){_pendingLogs.Clear();_droppedLogs=0;Logs.Clear();} }
}
