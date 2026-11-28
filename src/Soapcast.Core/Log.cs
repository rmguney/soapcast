namespace Soapcast;

/// <summary>Log sink: the app points it at Android's log and its log view. Logs never leave the device.</summary>
public static class Log
{
    public static Action<char, string>? Sink { get; set; }
    public static void I(string msg) => Sink?.Invoke('I', msg);
    public static void W(string msg) => Sink?.Invoke('W', msg);
    public static void E(string msg) => Sink?.Invoke('E', msg);
}
