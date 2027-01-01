using System;
using Microsoft.Extensions.Logging;

namespace OpenTransport.Session.Rest;

// Events carry the operation key (the catalog template, never path values) and the exception. The
// logging provider adds trace identifiers from Activity.Current. Credential validation logs only the
// exception type: a parser exception can carry the raw bearer token, which is never logged.
internal static partial class RestLog
{
    internal const string Category = "OpenTransport.Session.Rest";

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Error,
        Message = "Credential validation failed for REST operation {OperationKey} ({ExceptionType})."
    )]
    internal static partial void CredentialValidationFailed(
        ILogger logger,
        string operationKey,
        string exceptionType
    );

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Error,
        Message = "Authorization failed for REST operation {OperationKey}."
    )]
    internal static partial void AuthorizationFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Error,
        Message = "Rate limiter failed for REST operation {OperationKey}."
    )]
    internal static partial void RateLimiterFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Error,
        Message = "Unhandled exception in REST operation {OperationKey}."
    )]
    internal static partial void UnhandledException(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Error,
        Message = "Exception mapper failed for REST operation {OperationKey}."
    )]
    internal static partial void ExceptionMapperFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 6,
        Level = LogLevel.Error,
        Message = "Invalid invocation completion {Completion} for REST operation {OperationKey}."
    )]
    internal static partial void InvalidInvocationCompletion(
        ILogger logger,
        string operationKey,
        RestCompletion completion
    );

    [LoggerMessage(
        EventId = 7,
        Level = LogLevel.Warning,
        Message = "Exception mapper result for REST operation {OperationKey} was undeclared "
            + "or reserved; answered 500."
    )]
    internal static partial void ExceptionMapperResultCollapsed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 8,
        Level = LogLevel.Warning,
        Message = "Writing the response stream of REST operation {OperationKey} failed; aborted."
    )]
    internal static partial void ResponseWriteFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 9,
        Level = LogLevel.Warning,
        Message = "Problem of REST operation {OperationKey} could not be encoded or exceeded "
            + "64 KiB; answered 500."
    )]
    internal static partial void ProblemDowngraded(ILogger logger, string operationKey);

    [LoggerMessage(
        EventId = 10,
        Level = LogLevel.Error,
        Message = "Call scope initializer failed for REST operation {OperationKey}."
    )]
    internal static partial void CallScopeInitializerFailed(
        ILogger logger,
        string operationKey,
        Exception exception
    );

    [LoggerMessage(
        EventId = 11,
        Level = LogLevel.Error,
        Message = "The origin policy of a REST request failed; the request was refused with 403."
    )]
    internal static partial void OriginPolicyFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 12,
        Level = LogLevel.Warning,
        Message = "REST operation {OperationKey} response write timed out; connection aborted."
    )]
    internal static partial void ResponseWriteTimedOut(ILogger logger, string operationKey);
}
