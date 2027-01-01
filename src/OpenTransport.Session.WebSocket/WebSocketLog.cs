using System;
using Microsoft.Extensions.Logging;

namespace OpenTransport.Session.WebSocket;

// Operation events carry the operation key (the catalog template, never path values) and the
// exception; session scope events carry the exception when there is one. The logging provider adds
// trace identifiers from Activity.Current.
internal static partial class WebSocketLog
{
    internal const string Category = "OpenTransport.Session.WebSocket";

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Error,
        Message = "Unhandled exception in WebSocket operation {OperationKey}."
    )]
    internal static partial void UnhandledException(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Error,
        Message = "Exception mapper failed for WebSocket operation {OperationKey}."
    )]
    internal static partial void ExceptionMapperFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "Exception mapper result for WebSocket operation {OperationKey} was undeclared "
            + "or reserved; answered 500."
    )]
    internal static partial void ExceptionMapperResultCollapsed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Warning,
        Message = "Problem of WebSocket operation {OperationKey} could not be encoded or exceeded "
            + "64 KiB; answered 500."
    )]
    internal static partial void ProblemDowngraded(ILogger logger, string operationKey);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Warning,
        Message = "Writing the response stream of WebSocket operation {OperationKey} failed."
    )]
    internal static partial void ResponseWriteFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 6,
        Level = LogLevel.Error,
        Message = "Call scope initializer failed for WebSocket operation {OperationKey}."
    )]
    internal static partial void CallScopeInitializerFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 7,
        Level = LogLevel.Error,
        Message = "Session scope factory failed for a WebSocket session."
    )]
    internal static partial void SessionScopeFactoryFailed(ILogger logger, Exception? exception);

    [LoggerMessage(
        EventId = 8,
        Level = LogLevel.Error,
        Message = "Session scope factory timed out for a WebSocket session."
    )]
    internal static partial void SessionScopeFactoryTimedOut(ILogger logger);

    [LoggerMessage(
        EventId = 9,
        Level = LogLevel.Error,
        Message = "Session scope factory returned no scope for a WebSocket session."
    )]
    internal static partial void SessionScopeFactoryReturnedNull(ILogger logger);

    [LoggerMessage(
        EventId = 10,
        Level = LogLevel.Error,
        Message = "Session scope attach failed for a WebSocket session."
    )]
    internal static partial void SessionScopeAttachFailed(ILogger logger, Exception? exception);

    [LoggerMessage(
        EventId = 11,
        Level = LogLevel.Error,
        Message = "Session scope refresh hook failed for a WebSocket session."
    )]
    internal static partial void SessionScopeRefreshHookFailed(
        ILogger logger,
        Exception? exception
    );

    [LoggerMessage(
        EventId = 12,
        Level = LogLevel.Error,
        Message = "Session scope refresh hook timed out for a WebSocket session."
    )]
    internal static partial void SessionScopeRefreshHookTimedOut(ILogger logger);

    [LoggerMessage(
        EventId = 13,
        Level = LogLevel.Error,
        Message = "Late disposal of a WebSocket session scope failed."
    )]
    internal static partial void SessionScopeLateDisposalFailed(
        ILogger logger,
        Exception? exception
    );

    [LoggerMessage(
        EventId = 14,
        Level = LogLevel.Error,
        Message = "Session scope record hub list is invalid for a WebSocket session."
    )]
    internal static partial void SessionScopeInvalidRecordHubs(
        ILogger logger,
        Exception? exception
    );

    [LoggerMessage(
        EventId = 15,
        Level = LogLevel.Error,
        Message = "Rate limiter failed for WebSocket operation {OperationKey}."
    )]
    internal static partial void RateLimiterFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 16,
        Level = LogLevel.Warning,
        Message = "Rate limiter timed out for WebSocket operation {OperationKey}."
    )]
    internal static partial void RateLimiterTimedOut(ILogger logger, string operationKey);

    internal static void ReportRateLimiterFailure(
        ILogger logger,
        string operationKey,
        Exception? exception
    )
    {
        if (exception is not null)
        {
            RateLimiterFailed(logger, operationKey, exception);
        }
        else
        {
            RateLimiterTimedOut(logger, operationKey);
        }
    }

    [LoggerMessage(
        EventId = 17,
        Level = LogLevel.Error,
        Message = "Hub operation hook failed for WebSocket operation {OperationKey}."
    )]
    internal static partial void HubOperationHookFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    internal static void ReportScopeFault(
        ILogger logger,
        SessionScopeFaultKind kind,
        Exception? exception
    )
    {
        switch (kind)
        {
            case SessionScopeFaultKind.FactoryFailed:
                SessionScopeFactoryFailed(logger, exception);
                break;
            case SessionScopeFaultKind.FactoryTimedOut:
                SessionScopeFactoryTimedOut(logger);
                break;
            case SessionScopeFaultKind.FactoryReturnedNull:
                SessionScopeFactoryReturnedNull(logger);
                break;
            case SessionScopeFaultKind.AttachFailed:
                SessionScopeAttachFailed(logger, exception);
                break;
            case SessionScopeFaultKind.RefreshHookFailed:
                SessionScopeRefreshHookFailed(logger, exception);
                break;
            case SessionScopeFaultKind.RefreshHookTimedOut:
                SessionScopeRefreshHookTimedOut(logger);
                break;
            case SessionScopeFaultKind.LateDisposalFailed:
                SessionScopeLateDisposalFailed(logger, exception);
                break;
            case SessionScopeFaultKind.InvalidRecordHubs:
                SessionScopeInvalidRecordHubs(logger, exception);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    internal static void Report(
        ILogger logger,
        CallContext context,
        Exception exception,
        ExceptionMappingOutcome outcome
    )
    {
        if (outcome.CallScopeInitializerFault)
        {
            CallScopeInitializerFailed(logger, context.OperationKey, exception);
            return;
        }

        if (outcome.HubOperationHookFault)
        {
            HubOperationHookFailed(logger, context.OperationKey, exception);
            return;
        }

        if (outcome.TransportWriteFault)
        {
            ResponseWriteFailed(logger, context.OperationKey, exception);
            return;
        }

        if (outcome.ResultCollapsed)
        {
            ExceptionMapperResultCollapsed(logger, context.OperationKey, exception);
            return;
        }

        if (outcome.MapperException is not null)
        {
            ExceptionMapperFailed(logger, context.OperationKey, outcome.MapperException);
        }

        UnhandledException(logger, context.OperationKey, exception);
    }
}
