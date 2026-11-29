namespace Soapcast;

/// <summary>Logs never leave the device.</summary>
public static class Log
{
    public static Action<char, string>? Sink { get; set; }
    public static void I(string msg) => Sink?.Invoke('I', msg);
    public static void W(string msg) => Sink?.Invoke('W', msg);
    public static void E(string msg) => Sink?.Invoke('E', msg);

    /// <summary>Cancellations are normal, so they aren't logged.</summary>
    public static void Caught(string where, Exception e)
    {
        if (e is not OperationCanceledException) W($"{where}: {e.GetType().Name}: {e.Message}");
    }

    public static void Forget(this Task t, string what) =>
        t.ContinueWith(x => Caught(what, x.Exception!.GetBaseException()), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
}
