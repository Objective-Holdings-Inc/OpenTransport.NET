using System;
using Microsoft.Extensions.Logging;

namespace OpenTransport.Session.WebSocket;

// Events carry the operation key (the catalog template, never path values) and the exception. The
// logging provider adds trace identifiers from Activity.Current.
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

    internal static void Report(
        ILogger logger,
        CallContext context,
        Exception exception,
        ExceptionMappingOutcome outcome
    )
    {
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
