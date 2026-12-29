using System.Windows.Threading;
using AiVisionStudio.Services;
using AiVisionStudio.Views;

internal static partial class Program
{
    private static void CloseAfterStop()
    {
        // A modal save prompt pumps Dispatcher messages. Reproduce that without showing
        // a window, running a user project or clicking through a real save prompt.
        var dispatcher = Dispatcher.CurrentDispatcher;
        void Pump()
        {
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        var running = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsRunning))!;
        foreach (var mode in new[] { "automatic", "manual", "cancel", "stop-during-close" })
        {
            var window = new MainWindow();
            var vm = (MainViewModel)window.DataContext;
            Check(!vm.IsDirty && !window.IsVisible, "unsafe window fixture");
            int attempts = 0, closed = 0;
            window.Closed += (_, _) => closed++;
            window.Closing += (_, e) =>
            {
                attempts++;
                if (attempts == 1 && mode == "stop-during-close")
                {
                    running.SetValue(vm, false);
                    Pump();
                }
                if (attempts != 2) return;
                Pump();
                if (mode == "cancel") e.Cancel = true;
            };
            running.SetValue(vm, true);
            window.Close();
            Check(closed == 0 && attempts == 1, "closed before stop");
            if (mode != "stop-during-close")
            {
                running.SetValue(vm, false);
                running.SetValue(vm, false);
            }
            if (mode is "manual" or "cancel") window.Close();
            Pump();
            if (mode == "cancel")
            {
                Check(closed == 0 && attempts == 2 && vm.CanEdit, "deferred close overrode cancel");
                window.Close();
            }
            Check(closed == 1 && attempts == (mode == "cancel" ? 3 : 2), "close reentry " + mode);
        }
        Console.WriteLine("PASS deferred close, repeated stop updates, nested modal dispatch and cancel");
    }
}
