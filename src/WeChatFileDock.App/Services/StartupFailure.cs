using System.Collections;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace WeChatFileDock.App.Services;

/// <summary>Reports failures without depending on a working WinUI/XAML application.</summary>
internal static class StartupFailure
{
    private static int _showingDialog;

    public static void Report(Exception exception, string stage, bool showDialog = true, string? operationMessage = null)
    {
        // Even formatting a third-party exception can fail. Reporting must never hide the
        // original failure or prevent the caller from shutting down safely.
        try { Diagnostics.Write(stage + Environment.NewLine + FormatException(exception)); }
        catch { }

        if (!showDialog || !Environment.UserInteractive || Interlocked.Exchange(ref _showingDialog, 1) != 0) return;
        try
        {
            var logPath = @"%LOCALAPPDATA%\WeChatFileDock\Logs\app.log";
            try { logPath = Path.Combine(Diagnostics.DirectoryPath, "app.log"); }
            catch { }
            MessageBoxW(0,
                (operationMessage ?? "微信文件坞遇到错误，无法完成启动或当前操作。") + "\n\n" +
                "请查看诊断日志，将其中的错误信息提供给开发者：\n" + logPath,
                "微信文件坞出现错误", 0x00000010 | 0x00002000 | 0x00010000); // ERROR | TASKMODAL | SETFOREGROUND
        }
        catch { /* A missing desktop/native API must not cause another startup failure. */ }
        finally { Volatile.Write(ref _showingDialog, 0); }
    }

    internal static string FormatException(Exception exception)
    {
        var result = new StringBuilder();
        AppendException(result, exception, "Exception", new HashSet<Exception>(ReferenceEqualityComparer.Instance));
        return result.ToString();
    }

    private static void AppendException(StringBuilder result, Exception exception, string name, HashSet<Exception> seen)
    {
        result.Append(name).Append(": ").Append(exception.GetType().FullName)
            .Append("; HResult=0x").AppendLine(exception.HResult.ToString("X8", CultureInfo.InvariantCulture));
        if (!seen.Add(exception)) { result.AppendLine("[already recorded]"); return; }
        try { result.AppendLine(exception.ToString()); }
        catch { result.AppendLine("[Exception.ToString failed]"); }

        // CsWinRT preserves IRestrictedErrorInfo in Exception.Data, including Description,
        // RestrictedDescription, RestrictedErrorReference and RestrictedCapabilitySid.
        // Read the captured data instead of consuming potentially unrelated thread-local
        // error info with GetRestrictedErrorInfo after an await or another WinRT call.
        // https://github.com/microsoft/CsWinRT/blob/master/src/WinRT.Runtime/ExceptionHelpers.cs
        try
        {
            foreach (DictionaryEntry entry in exception.Data)
            {
                var key = SafeValue(entry.Key);
                result.Append("Data[").Append(key).Append("] = ").AppendLine(SafeValue(entry.Value));
                if (entry.Value is Exception nested) AppendException(result, nested, "Data[" + key + "] exception", seen);
            }
        }
        catch { result.AppendLine("[Exception.Data could not be fully read]"); }

        if (exception.InnerException is { } inner) AppendException(result, inner, "InnerException", seen);
        if (exception is AggregateException aggregate)
            for (var index = 0; index < aggregate.InnerExceptions.Count; index++)
                AppendException(result, aggregate.InnerExceptions[index], $"InnerExceptions[{index}]", seen);
    }

    private static string SafeValue(object? value)
    {
        // Do not invoke arbitrary ToString implementations or unwrap COM error objects.
        // The useful WinRT descriptions are strings; opaque values retain their type.
        try
        {
            return value switch
            {
                null => "<null>",
                string text => text,
                char or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                    => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>",
                Guid guid => guid.ToString(),
                DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
                TimeSpan duration => duration.ToString("c", CultureInfo.InvariantCulture),
                Enum item => item.ToString(),
                _ => "<" + value.GetType().FullName + ">"
            };
        }
        catch { return "<unreadable>"; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
}
