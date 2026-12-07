using System.Reflection;
using SPTarkov.Common.Models.Logging;

namespace BOOBS.Tests.Fixtures;

public sealed class LogCapture
{
    public List<(string Level, string Message)> Entries { get; } = [];
    public List<string> Infos { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];
    public List<string> Successes { get; } = [];
    public List<string> WarningsAndErrors { get; } = [];
}

#pragma warning disable CA1852 // DispatchProxy.Create<T, TProxy> requires an unsealed proxy class at runtime.
public class TestLoggerProxy : DispatchProxy
#pragma warning restore CA1852
{
    private LogCapture? _capture;

    public List<(string Level, string Message)> Entries => _capture?.Entries ?? [];
    public LogCapture Capture => _capture ?? throw new InvalidOperationException("No-op logger proxy has no LogCapture.");

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (_capture != null && targetMethod != null)
        {
            if (args is { Length: > 0 } && args[0] is string msg)
            {
                _capture.Entries.Add((targetMethod.Name, msg));

                if (targetMethod.Name.Contains("Warning", StringComparison.OrdinalIgnoreCase)
                    || targetMethod.Name.Contains("Error", StringComparison.OrdinalIgnoreCase)
                    || targetMethod.Name.Contains("Critical", StringComparison.OrdinalIgnoreCase))
                {
                    _capture.WarningsAndErrors.Add(msg);
                }
            }

            string text = args is { Length: > 0 } ? args[0]?.ToString() ?? string.Empty : string.Empty;
            switch (targetMethod.Name)
            {
                case "Info":
                    _capture.Infos.Add(text);
                    break;
                case "Warning":
                    _capture.Warnings.Add(text);
                    break;
                case "Error":
                case "Critical":
                    _capture.Errors.Add(text);
                    break;
                case "Success":
                    _capture.Successes.Add(text);
                    break;
            }
        }

        Type? ret = targetMethod?.ReturnType;
        if (ret == null || ret == typeof(void))
        {
            return null;
        }

        return ret.IsValueType ? Activator.CreateInstance(ret) : null;
    }

    public static ISptLogger<T> CreateNoOp<T>() =>
        Create<ISptLogger<T>, TestLoggerProxy>();

    public static (ISptLogger<T> Logger, TestLoggerProxy Recorder) CreateRecording<T>()
    {
        ISptLogger<T> proxy = Create<ISptLogger<T>, TestLoggerProxy>();
        TestLoggerProxy recorder = (TestLoggerProxy)(object)proxy;
        recorder._capture = new LogCapture();
        return (proxy, recorder);
    }

    public static ISptLogger<T> CreateRecording<T>(out LogCapture capture)
    {
        ISptLogger<T> proxy = Create<ISptLogger<T>, TestLoggerProxy>();
        capture = new LogCapture();
        ((TestLoggerProxy)(object)proxy)._capture = capture;
        return proxy;
    }

    public static ISptLogger<T> CreateCapturingWarningsAndErrors<T>(out List<string> messages)
    {
        ISptLogger<T> logger = CreateRecording<T>(out LogCapture capture);
        messages = capture.WarningsAndErrors;
        return logger;
    }
}
