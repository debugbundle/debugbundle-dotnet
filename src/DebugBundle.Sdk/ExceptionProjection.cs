namespace DebugBundle;

// Caller snapshots use only the base Exception getters and a closed allowlist of
// immutable-string BCL Message overrides (never AggregateException, ArgumentOutOfRangeException,
// or user overrides). Full overrides and ToString run on the sender after admission.
internal static class ExceptionProjection
{
    private const string Unavailable = "Exception details unavailable";
    private static readonly HashSet<Type> TrustedMessageDeclaringTypes = new()
    {
        typeof(Exception),
        typeof(ArgumentException),
        typeof(ArgumentNullException),
        typeof(ObjectDisposedException),
        typeof(FileNotFoundException),
        typeof(FileLoadException),
        typeof(BadImageFormatException),
        typeof(TypeLoadException)
    };

    internal static Dictionary<string, object?> Snapshot(Exception exception, bool allowVirtual = false, bool includeInner = true)
    {
        var type = exception.GetType();
        var message = Message(exception, allowVirtual);
        var fallback = (type.FullName ?? type.Name) + ": " + message;
        string stack;
        try
        {
            if (allowVirtual) stack = exception.ToString();
            else stack = IsBaseGetter(exception, nameof(Exception.StackTrace)) && exception.StackTrace is { Length: > 0 } trace
                ? fallback + Environment.NewLine + trace : fallback;
        }
        catch { stack = fallback; }
        var result = new Dictionary<string, object?>
        {
            ["type"] = type.FullName ?? type.Name,
            ["message"] = message,
            ["stack"] = stack,
            ["hresult"] = exception.HResult
        };
        if (includeInner && exception.InnerException is { } inner)
        {
            var nested = Snapshot(inner, allowVirtual, includeInner: false);
            nested["name"] = nested["type"];
            nested.Remove("type");
            result["inner_exception"] = nested;
        }
        return result;
    }

    internal static string Message(Exception exception, bool allowVirtual = false)
    {
        try
        {
            if (!allowVirtual && !IsTrustedMessageGetter(exception)) return Unavailable;
            var message = exception.Message;
            return string.IsNullOrWhiteSpace(message) ? exception.GetType().Name : message;
        }
        catch { return Unavailable; }
    }

    internal static bool IsBaseGetter(Exception exception, string property)
    {
        try
        {
            return exception.GetType().GetProperty(property)?.GetMethod?.DeclaringType == typeof(Exception);
        }
        catch (System.Reflection.AmbiguousMatchException)
        {
            return false;
        }
    }

    internal static bool IsTrustedMessageGetter(Exception exception)
    {
        try
        {
            var declaringType = exception.GetType().GetProperty(nameof(Exception.Message))?.GetMethod?.DeclaringType;
            return declaringType != null && TrustedMessageDeclaringTypes.Contains(declaringType);
        }
        catch (System.Reflection.AmbiguousMatchException)
        {
            return false;
        }
    }

    internal static void Enrich(DebugBundleEventEnvelope envelope, bool captureEvidence = false, bool fatal = false)
    {
        var pending = envelope.PendingException;
        envelope.PendingException = null;
        if (pending == null || !pending.TryGetTarget(out var exception)) return;
        var summary = Snapshot(exception, allowVirtual: !fatal);
        if (envelope.EventType == "backend_exception")
        {
            envelope.Payload["message"] = summary["message"];
            envelope.Payload["stack"] = summary["stack"];
            if (captureEvidence) envelope.Payload["exception_evidence"] = ExceptionEvidence.Collect(exception, (string)summary["message"]!, fatal,
                summary.TryGetValue("inner_exception", out var retainedInner) && retainedInner is Dictionary<string, object?> retained ? retained["message"] as string : null);
            envelope.Context ??= new Dictionary<string, object?>();
            envelope.Context["exception_hresult"] = summary["hresult"];
            if (summary.TryGetValue("inner_exception", out var inner)) envelope.Context["inner_exception"] = inner;
        }
        else if (envelope.EventType == "log_event" && envelope.Payload.TryGetValue("attributes", out var attributes) &&
                 attributes is Dictionary<string, object?> fields)
        {
            fields["exception"] = summary;
        }
    }
}
