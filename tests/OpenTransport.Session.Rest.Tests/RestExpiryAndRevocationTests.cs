using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestExpiryAndRevocationTests
{
    private const string IssuerA = "https://issuer-a.example";
    private const string IssuerB = "https://issuer-b.example";
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task HostOptionsValidateBoundsAndNullArguments()
    {
        var validator = new RestValidator();
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                MaximumCredentialLifetime = TimeSpan.FromSeconds(29),
            };
        });
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                MaximumCredentialLifetime = TimeSpan.FromHours(24) + TimeSpan.FromTicks(1),
            };
        });
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                ExpiryGrace = TimeSpan.FromTicks(-1),
            };
        });
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                ExpiryGrace = TimeSpan.FromSeconds(31),
            };
        });
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                TerminalWriteDeadline = TimeSpan.Zero,
            };
        });
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                TerminalWriteDeadline = TimeSpan.FromSeconds(31),
            };
        });

        var options = new RestHostOptions(["https://app.example"], validator);
        Expect.Throws<ArgumentNullException>(() => options.CountBySubject(null!, IssuerA));
        Expect.Throws<ArgumentNullException>(() => options.CountBySubject("s1", null!));
        try
        {
            _ = await options.RevokeBySubjectAsync(null!, IssuerA);
            Expect.That(false, "expected ArgumentNullException for null subject");
        }
        catch (ArgumentNullException)
        {
            // Expected.
        }

        try
        {
            _ = await options.RevokeBySubjectAsync("s1", null!);
            Expect.That(false, "expected ArgumentNullException for null issuer");
        }
        catch (ArgumentNullException)
        {
            // Expected.
        }
    }

    [Test]
    public async Task EntryExpiryRefusesAlreadyExpiredAndClockSkewTokens()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var handlerCalls = 0;
        var validator = new DelegateValidator(
            (token, now, _) =>
            {
                var expiry = token == "expired-past" ? now.AddSeconds(-1) : now;
                return new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        expiry
                    )
                );
            }
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock);
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "GET",
                        "v1/items/unary",
                        new OperationDescriptor("v1/items/unary", CallShape.Unary, [], ["member"]),
                        (invocation, _) =>
                        {
                            handlerCalls++;
                            invocation.CompleteUnary(Wires.JsonString("ok"));
                            return ValueTask.CompletedTask;
                        }
                    ),
                    options
                );
            }
        );

        foreach (var token in new[] { "expired-past", "expired-now" })
        {
            var answer = await RestHttp.SendAsync(host.Client, "GET", "/v1/items/unary", token);
            Expect.That(answer.Status == 401, $"{token} status={answer.Status}");
            Expect.That(
                answer.Header("WWW-Authenticate") == "Bearer",
                $"{token} www-auth={answer.Header("WWW-Authenticate")}"
            );
            var problem = RestHttp.ReadProblem(answer.Body);
            Expect.That(problem.Title == "unauthenticated", problem.Title);
            Expect.That(problem.Detail is null, "detail must be null");
        }

        Expect.That(handlerCalls == 0, $"handlerCalls={handlerCalls}");
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "count must be 0");
    }

    [Test]
    public async Task MaximumCredentialLifetimeCapsNullAndExcessiveExpiry()
    {
        foreach (var mode in new[] { "null", "excessive" })
        {
            var clock = new ManualTimeProvider(BaseTime);
            var validator = new DelegateValidator(
                (_, now, _) =>
                {
                    DateTimeOffset? expiry = mode == "null" ? null : now.AddHours(10);
                    return new ValueTask<CredentialValidation>(
                        CredentialValidation.Accept(
                            new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                            expiry
                        )
                    );
                }
            );
            var options = new RestHostOptions(
                ["https://app.example"],
                validator,
                timeProvider: clock
            )
            {
                MaximumCredentialLifetime = TimeSpan.FromSeconds(30),
                ExpiryGrace = TimeSpan.FromSeconds(5),
            };
            var firstSent = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var canceled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await using var host = await StartTestHostAsync(
                options,
                app =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "POST",
                            "v1/items/watch",
                            new OperationDescriptor(
                                "v1/items/watch",
                                CallShape.ServerStream,
                                [],
                                ["member"]
                            ),
                            (invocation, cancellation) =>
                            {
                                invocation.CompleteServerStream(
                                    WaitAfterFirstAsync(
                                        invocation.Codec,
                                        firstSent,
                                        canceled,
                                        cancellation
                                    )
                                );
                                return ValueTask.CompletedTask;
                            }
                        ),
                        options
                    );
                }
            );

            using var request = CreateStreamRequest(
                "s1",
                "application/vnd.opentransport.json-frames"
            );
            using var response = await host
                .Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(
                (int)response.StatusCode == 200,
                $"{mode} status={(int)response.StatusCode}"
            );
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new FrameStreamReader(stream);
            var firstFrame = await reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(
                firstFrame is { Type: FrameType.Message },
                $"{mode} expected first MESSAGE"
            );
            await firstSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            clock.Advance(TimeSpan.FromSeconds(34));
            Expect.That(
                !canceled.Task.IsCompleted && options.CountBySubject("s1", IssuerA) == 1,
                $"{mode} must remain active before cap + grace"
            );

            clock.Advance(TimeSpan.FromSeconds(1));
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var terminal = await reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(terminal is { Type: FrameType.Problem }, $"{mode} expected PROBLEM frame");
            var problem = ReadProblemPayload(SessionCodecKind.Json, terminal!.Payload);
            Expect.That(problem.Status == 401 && problem.Title == "unauthenticated", problem.Title);
            Expect.That(problem.Detail is null, "detail must be null");
            Expect.That(
                await reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5)) is null,
                $"{mode} expected EOF after PROBLEM"
            );
            Expect.That(options.CountBySubject("s1", IssuerA) == 0, $"{mode} count after close");
        }
    }

    [Test]
    public async Task MidStreamExpiryPlusGraceTerminatesJsonAndMessagePackStreams()
    {
        foreach (var codec in new[] { SessionCodecKind.Json, SessionCodecKind.MessagePack })
        {
            var clock = new ManualTimeProvider(BaseTime);
            var validator = new DelegateValidator(
                (_, now, _) =>
                    new ValueTask<CredentialValidation>(
                        CredentialValidation.Accept(
                            new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                            now.AddSeconds(10)
                        )
                    )
            );
            var options = new RestHostOptions(
                ["https://app.example"],
                validator,
                timeProvider: clock
            )
            {
                ExpiryGrace = TimeSpan.FromSeconds(5),
            };
            var firstSent = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var canceled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await using var host = await StartTestHostAsync(
                options,
                app =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "POST",
                            "v1/items/watch",
                            new OperationDescriptor(
                                "v1/items/watch",
                                CallShape.ServerStream,
                                [],
                                ["member"]
                            ),
                            (invocation, cancellation) =>
                            {
                                invocation.CompleteServerStream(
                                    WaitAfterFirstAsync(
                                        invocation.Codec,
                                        firstSent,
                                        canceled,
                                        cancellation
                                    )
                                );
                                return ValueTask.CompletedTask;
                            }
                        ),
                        options
                    );
                }
            );

            var accept =
                codec == SessionCodecKind.MessagePack
                    ? "application/vnd.opentransport.msgpack-frames"
                    : "application/vnd.opentransport.json-frames";
            using var request = CreateStreamRequest("s1", accept, codec);
            using var response = await host
                .Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(
                (int)response.StatusCode == 200,
                $"{codec} status={(int)response.StatusCode}"
            );
            Expect.That(
                response.Headers.CacheControl?.NoStore == true,
                $"{codec} expected Cache-Control: no-store"
            );

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new FrameStreamReader(stream);
            var firstFrame = await reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(firstFrame is { Type: FrameType.Message }, $"{codec} expected MESSAGE");
            await firstSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Inside expiry grace window (10 s + 4.999 s < 15 s): stream must stay open.
            clock.Advance(TimeSpan.FromSeconds(10));
            Expect.That(
                !canceled.Task.IsCompleted,
                $"{codec} must survive expiry entry into grace"
            );
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            Expect.That(!canceled.Task.IsCompleted, $"{codec} must survive until end of grace");

            clock.Advance(TimeSpan.FromMilliseconds(1));
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var terminal = await reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(terminal is { Type: FrameType.Problem }, $"{codec} expected PROBLEM");
            var problem = ReadProblemPayload(codec, terminal!.Payload);
            Expect.That(problem.Status == 401, $"{codec} status={problem.Status}");
            Expect.That(problem.Title == "unauthenticated", $"{codec} title={problem.Title}");
            Expect.That(problem.Detail is null, $"{codec} detail must be null");
            Expect.That(
                await reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5)) is null,
                $"{codec} expected EOF after PROBLEM"
            );
            Expect.That(options.CountBySubject("s1", IssuerA) == 0, $"{codec} count after expiry");
        }
    }

    [Test]
    public async Task PreFirstFrameExpiryReturnsHttp401WithNoStore()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (_, now, _) =>
                new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        now.AddSeconds(10)
                    )
                )
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock)
        {
            ExpiryGrace = TimeSpan.FromSeconds(5),
        };
        var enteredStream = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "POST",
                        "v1/items/watch",
                        new OperationDescriptor(
                            "v1/items/watch",
                            CallShape.ServerStream,
                            [],
                            ["member"]
                        ),
                        (invocation, cancellation) =>
                        {
                            invocation.CompleteServerStream(
                                WaitBeforeFirstAsync(enteredStream, canceled, cancellation)
                            );
                            return ValueTask.CompletedTask;
                        }
                    ),
                    options
                );
            }
        );

        using var request = CreateStreamRequest("s1", "application/vnd.opentransport.json-frames");
        var sending = host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await enteredStream.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(15));
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var response = await sending.WaitAsync(TimeSpan.FromSeconds(5));
        var body = await response.Content.ReadAsByteArrayAsync();
        Expect.That((int)response.StatusCode == 401, $"status={(int)response.StatusCode}");
        Expect.That(
            response.Headers.WwwAuthenticate.ToString() == "Bearer",
            $"www-auth={response.Headers.WwwAuthenticate}"
        );
        Expect.That(
            response.Headers.CacheControl?.NoStore == true,
            "expected Cache-Control: no-store"
        );
        var problem = RestHttp.ReadProblem(body);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "count must be 0");
    }

    [Test]
    public async Task UnaryCallRevokedBeforeResponseStartsReturns401EvenIfHandlerIgnoresToken()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (_, now, _) =>
                new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        now.AddSeconds(300)
                    )
                )
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "GET",
                        "v1/items/unary",
                        new OperationDescriptor("v1/items/unary", CallShape.Unary, [], ["member"]),
                        async (invocation, _) =>
                        {
                            entered.TrySetResult();
                            await release.Task.ConfigureAwait(false);
                            // Deliberately ignore cancellation and attempt to complete with 200.
                            invocation.CompleteUnary(Wires.JsonString("should-not-escape"));
                        }
                    ),
                    options
                );
            }
        );

        var sending = RestHttp.SendAsync(host.Client, "GET", "/v1/items/unary", "s1");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Expect.That(options.CountBySubject("s1", IssuerA) == 1, "active unary count should be 1");

        var revoked = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(revoked == 1, $"revoked={revoked}");
        release.TrySetResult();

        var answer = await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Expect.That(answer.Status == 401, $"status={answer.Status}");
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            $"www-auth={answer.Header("WWW-Authenticate")}"
        );
        Expect.That(
            answer.Header("Cache-Control") == "no-store",
            $"cache-control={answer.Header("Cache-Control")}"
        );
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "count must be 0");
    }

    [Test]
    public async Task CountAndRevokeBySubjectTargetOnlyMatchingAuthenticatedStreams()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (token, now, _) =>
            {
                var principal = token switch
                {
                    "s1-a" => new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                    "s2-a" => new SessionPrincipal("s2", IssuerA, ["member"], issuedAt: null),
                    "s1-b" => new SessionPrincipal("s1", IssuerB, ["member"], issuedAt: null),
                    _ => null,
                };
                return new ValueTask<CredentialValidation>(
                    principal is null
                        ? CredentialValidation.Refused
                        : CredentialValidation.Accept(principal, now.AddSeconds(300))
                );
            }
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock);
        var releaseSurvivors = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "POST",
                        "v1/items/watch",
                        new OperationDescriptor(
                            "v1/items/watch",
                            CallShape.ServerStream,
                            [],
                            ["member"]
                        ),
                        (invocation, cancellation) =>
                        {
                            invocation.CompleteServerStream(
                                WaitForReleaseOrCancelAsync(
                                    invocation.Codec,
                                    releaseSurvivors.Task,
                                    cancellation
                                )
                            );
                            return ValueTask.CompletedTask;
                        }
                    ),
                    options
                );
                app.MapOpenTransportRest(
                    new RestOperation(
                        "POST",
                        "v1/public/watch",
                        new OperationDescriptor(
                            "v1/public/watch",
                            CallShape.ServerStream,
                            [],
                            null
                        ),
                        (invocation, cancellation) =>
                        {
                            invocation.CompleteServerStream(
                                WaitForReleaseOrCancelAsync(
                                    invocation.Codec,
                                    releaseSurvivors.Task,
                                    cancellation
                                )
                            );
                            return ValueTask.CompletedTask;
                        }
                    ),
                    options
                );
            }
        );

        using var s1First = await OpenStreamAsync(host.Client, "/v1/items/watch", "s1-a");
        using var s1Second = await OpenStreamAsync(host.Client, "/v1/items/watch", "s1-a");
        using var s2Stream = await OpenStreamAsync(host.Client, "/v1/items/watch", "s2-a");
        using var otherIssuer = await OpenStreamAsync(host.Client, "/v1/items/watch", "s1-b");
        using var anonymous = await OpenStreamAsync(host.Client, "/v1/public/watch", null);

        Expect.That(options.CountBySubject("s1", IssuerA) == 2, "s1/A count");
        Expect.That(options.CountBySubject("s2", IssuerA) == 1, "s2/A count");
        Expect.That(options.CountBySubject("s1", IssuerB) == 1, "s1/B count");
        Expect.That(options.CountBySubject("missing", IssuerA) == 0, "missing count");

        var revoked = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(revoked == 2, $"revoked={revoked}");
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "s1/A count after revoke");
        Expect.That(options.CountBySubject("s2", IssuerA) == 1, "s2/A survives");
        Expect.That(options.CountBySubject("s1", IssuerB) == 1, "s1/B survives");

        var secondRevoke = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(secondRevoke == 0, $"secondRevoke={secondRevoke}");

        foreach (var target in new[] { s1First, s1Second })
        {
            var terminal = await target.Reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(terminal is { Type: FrameType.Problem }, "expected PROBLEM for revoked");
            var problem = ReadProblemPayload(SessionCodecKind.Json, terminal!.Payload);
            Expect.That(problem.Status == 401 && problem.Title == "unauthenticated", problem.Title);
            Expect.That(problem.Detail is null, "detail must be null");
            Expect.That(
                await target.Reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5)) is null,
                "expected EOF after PROBLEM"
            );
        }

        releaseSurvivors.TrySetResult();
        foreach (var survivor in new[] { s2Stream, otherIssuer, anonymous })
        {
            var end = await survivor.Reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(
                end is { Type: FrameType.End },
                $"expected END for survivor, got {end?.Type}"
            );
            Expect.That(
                await survivor.Reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5)) is null,
                "expected EOF after END"
            );
        }

        Expect.That(options.CountBySubject("s2", IssuerA) == 0, "s2/A count after completion");
        Expect.That(options.CountBySubject("s1", IssuerB) == 0, "s1/B count after completion");
    }

    [Test]
    public async Task RevokeDuringValidateAsyncFailsClosedBeforeHandler()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseValidation = new TaskCompletionSource<CredentialValidation>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerCalls = 0;
        var validator = new DelegateValidator(
            async (_, _, _) =>
            {
                validationEntered.TrySetResult();
                return await releaseValidation.Task.ConfigureAwait(false);
            }
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock);
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "GET",
                        "v1/items/unary",
                        new OperationDescriptor("v1/items/unary", CallShape.Unary, [], ["member"]),
                        (invocation, _) =>
                        {
                            handlerCalls++;
                            invocation.CompleteUnary(Wires.JsonString("ok"));
                            return ValueTask.CompletedTask;
                        }
                    ),
                    options
                );
            }
        );

        var sending = RestHttp.SendAsync(host.Client, "GET", "/v1/items/unary", "s1");
        await validationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "pending call must not be counted");
        var revoked = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(revoked == 0, $"pending revoke returns 0, got {revoked}");

        releaseValidation.TrySetResult(
            CredentialValidation.Accept(
                new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                BaseTime.AddSeconds(300)
            )
        );

        var answer = await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Expect.That(answer.Status == 401, $"status={answer.Status}");
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            $"www-auth={answer.Header("WWW-Authenticate")}"
        );
        Expect.That(
            answer.Header("Cache-Control") == "no-store",
            $"cache-control={answer.Header("Cache-Control")}"
        );
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerCalls == 0, $"handler must not run, got {handlerCalls}");
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "count must remain 0");
    }

    [Test]
    public async Task MidFrameRevocationAbortsWithoutAppendingProblemFrame()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (_, now, _) =>
                new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        now.AddSeconds(300)
                    )
                )
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock);
        var writeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var responseFeature = new TrackingResponseFeature();
        using var lifetime = new RecordingLifetimeFeature();
        using var requestBody = new MemoryStream("{}"u8.ToArray());
        using var stream = new BlockingWriteStream(
            blockOnWriteNumber: 1,
            writeStarted,
            responseFeature
        );
        var context = CreateDirectContext(stream, requestBody, responseFeature, lifetime, "s1");
        var operation = new RestOperation(
            "POST",
            "v1/items/watch",
            new OperationDescriptor("v1/items/watch", CallShape.ServerStream, [], ["member"]),
            (invocation, _) =>
            {
                invocation.CompleteServerStream(SingleItemAsync(invocation.Codec));
                return ValueTask.CompletedTask;
            }
        );

        var handling = RestEndpointRuntime.HandleAsync(context, operation, options);
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var revoked = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(revoked == 1, $"revoked={revoked}");
        await handling.WaitAsync(TimeSpan.FromSeconds(5));

        Expect.That(lifetime.AbortCount == 1, $"expected 1 Abort, got {lifetime.AbortCount}");
        Expect.That(
            stream.WriteCount == 1,
            $"expected no trailing PROBLEM write, got {stream.WriteCount}"
        );
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "count must be 0");
    }

    [Test]
    public async Task StalledTerminalProblemWriteAbortsAfterTerminalWriteDeadline()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (_, now, _) =>
                new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        now.AddSeconds(300)
                    )
                )
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock)
        {
            TerminalWriteDeadline = TimeSpan.FromSeconds(5),
        };
        var firstSent = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var problemWriteStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var responseFeature = new TrackingResponseFeature();
        using var lifetime = new RecordingLifetimeFeature();
        using var requestBody = new MemoryStream("{}"u8.ToArray());
        // Write 1 succeeds (MESSAGE); write 2 stalls (terminal PROBLEM frame).
        using var stream = new BlockingWriteStream(
            blockOnWriteNumber: 2,
            problemWriteStarted,
            responseFeature
        );
        var context = CreateDirectContext(stream, requestBody, responseFeature, lifetime, "s1");
        var operation = new RestOperation(
            "POST",
            "v1/items/watch",
            new OperationDescriptor("v1/items/watch", CallShape.ServerStream, [], ["member"]),
            (invocation, cancellation) =>
            {
                invocation.CompleteServerStream(
                    WaitAfterFirstAsync(invocation.Codec, firstSent, canceled, cancellation)
                );
                return ValueTask.CompletedTask;
            }
        );

        var handling = RestEndpointRuntime.HandleAsync(context, operation, options);
        await firstSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var revoked = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(revoked == 1, $"revoked={revoked}");
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await problemWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(4));
        Expect.That(
            !handling.IsCompleted && lifetime.AbortCount == 0,
            "must wait for TerminalWriteDeadline before aborting"
        );

        clock.Advance(TimeSpan.FromSeconds(1));
        await handling.WaitAsync(TimeSpan.FromSeconds(5));

        Expect.That(lifetime.AbortCount == 1, $"expected 1 Abort, got {lifetime.AbortCount}");
        Expect.That(stream.WriteCount == 2, $"writeCount={stream.WriteCount}");
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "count must be 0");
    }

    private static async Task<WebApplicationHost> StartTestHostAsync(
        RestHostOptions options,
        Action<WebApplication> map
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        map(app);
        await app.StartAsync().ConfigureAwait(false);
        return new WebApplicationHost(app, app.GetTestClient());
    }

    private static HttpRequestMessage CreateStreamRequest(
        string? token,
        string accept,
        SessionCodecKind codec = SessionCodecKind.Json
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/items/watch");
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        request.Headers.TryAddWithoutValidation("Accept", accept);
        byte[] body =
            codec == SessionCodecKind.MessagePack ? [0xC0] : "{}"u8.ToArray();
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            codec == SessionCodecKind.MessagePack ? "application/msgpack" : "application/json"
        );
        request.Content = content;
        return request;
    }

    private static async Task<OpenStream> OpenStreamAsync(
        HttpClient client,
        string path,
        string? token
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        request.Headers.TryAddWithoutValidation(
            "Accept",
            "application/vnd.opentransport.json-frames"
        );
        var content = new ByteArrayContent("{}"u8.ToArray());
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        request.Content = content;
        var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Stream? stream = null;
        try
        {
            Expect.That(
                (int)response.StatusCode == 200,
                $"{path} status={(int)response.StatusCode}"
            );
            stream = await response.Content.ReadAsStreamAsync();
            var reader = new FrameStreamReader(stream);
            var first = await reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Expect.That(first is { Type: FrameType.Message }, $"{path} expected initial MESSAGE");
            return new OpenStream(response, stream, reader);
        }
        catch
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            response.Dispose();
            throw;
        }
    }

    private static DefaultHttpContext CreateDirectContext(
        Stream responseStream,
        Stream requestBody,
        TrackingResponseFeature responseFeature,
        RecordingLifetimeFeature lifetime,
        string token
    )
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Features.Set<IHttpResponseBodyFeature>(
            new StreamResponseBodyFeature(responseStream)
        );
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/v1/items/watch";
        context.Request.ContentType = "application/json";
        context.Request.Headers.Accept = "application/vnd.opentransport.json-frames";
        context.Request.Headers.Authorization = "Bearer " + token;
        context.Request.Body = requestBody;
        return context;
    }

    private static Problem ReadProblemPayload(SessionCodecKind codec, ReadOnlyMemory<byte> payload)
    {
        var reason = ProtocolCodec.ReadProblem(codec, payload.Span, out var problem);
        Expect.That(reason == WireReason.None && problem is not null, "problem: " + reason);
        return problem!;
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> SingleItemAsync(
        SessionCodecKind codec
    )
    {
        yield return Wires.Tick(codec, 1);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> WaitAfterFirstAsync(
        SessionCodecKind codec,
        TaskCompletionSource firstSent,
        TaskCompletionSource canceled,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return Wires.Tick(codec, 1);
        firstSent.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled.TrySetResult();
            throw;
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> WaitBeforeFirstAsync(
        TaskCompletionSource entered,
        TaskCompletionSource canceled,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        entered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled.TrySetResult();
            throw;
        }

        yield break;
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> WaitForReleaseOrCancelAsync(
        SessionCodecKind codec,
        Task release,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return Wires.Tick(codec, 1);
        await release.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class DelegateValidator(
        Func<string, DateTimeOffset, CancellationToken, ValueTask<CredentialValidation>> validate
    ) : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) => validate(token, now, cancellationToken);
    }

    [Test]
    public async Task ServerStreamIgnoringCancellationToken_TerminatesImmediatelyOnRevocationAndDisposesAfterUnblock()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (_, now, _) =>
                new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        now.AddSeconds(300)
                    )
                )
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock);
        var secondMoveStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseSecond = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondMoveFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var disposed = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "POST",
                        "v1/items/watch",
                        new OperationDescriptor(
                            "v1/items/watch",
                            CallShape.ServerStream,
                            [],
                            ["member"]
                        ),
                        (invocation, _) =>
                        {
                            invocation.CompleteServerStream(
                                new UncancelableSecondItemEnumerable(
                                    invocation.Codec,
                                    secondMoveStarted,
                                    releaseSecond,
                                    secondMoveFinished,
                                    disposed
                                )
                            );
                            return ValueTask.CompletedTask;
                        }
                    ),
                    options
                );
            }
        );

        using var open = await OpenStreamAsync(host.Client, "/v1/items/watch", "s1");
        await secondMoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var revoked = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(revoked == 1, $"revoked={revoked}");

        var terminal = await open.Reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Expect.That(terminal is { Type: FrameType.Problem }, "expected 401 PROBLEM frame");
        var problem = ReadProblemPayload(SessionCodecKind.Json, terminal!.Payload);
        Expect.That(problem.Status == 401 && problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(
            await open.Reader.ReadNextAsync().WaitAsync(TimeSpan.FromSeconds(5)) is null,
            "expected EOF after PROBLEM"
        );
        Expect.That(
            !disposed.Task.IsCompleted,
            "enumerator must not be disposed while MoveNextAsync is still pending"
        );

        releaseSecond.TrySetResult();
        var sawMoveFinished = await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Expect.That(
            sawMoveFinished,
            "enumerator DisposeAsync must run only after pending MoveNextAsync finishes"
        );
        Expect.That(options.CountBySubject("s1", IssuerA) == 0, "count must be 0");
    }

    [Test]
    public async Task ExpiryTimerCallbackThrowing_DoesNotCrashProcessAndReturns401()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (_, now, _) =>
                new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        now.AddSeconds(10)
                    )
                )
        );
        var options = new RestHostOptions(["https://app.example"], validator, timeProvider: clock)
        {
            ExpiryGrace = TimeSpan.FromSeconds(5),
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "GET",
                        "v1/items/unary",
                        new OperationDescriptor("v1/items/unary", CallShape.Unary, [], ["member"]),
                        async (invocation, cancellation) =>
                        {
                            using var reg = cancellation.Register(
                                static () => throw new InvalidOperationException("callback boom")
                            );
                            entered.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation)
                                .ConfigureAwait(false);
                            invocation.CompleteUnary(Wires.JsonString("unreachable"));
                        }
                    ),
                    options
                );
            }
        );

        var sending = RestHttp.SendAsync(host.Client, "GET", "/v1/items/unary", "s1");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(15));

        var answer = await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Expect.That(answer.Status == 401, $"status={answer.Status}");
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            $"www-auth={answer.Header("WWW-Authenticate")}"
        );
        Expect.That(
            answer.Header("Cache-Control") == "no-store",
            $"cache-control={answer.Header("Cache-Control")}"
        );
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
    }

    [Test]
    public async Task RevokedDuringAuthorization_Returns401Over403AndSkipsHandler()
    {
        var clock = new ManualTimeProvider(BaseTime);
        var validator = new DelegateValidator(
            (_, now, _) =>
                new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("s1", IssuerA, ["member"], issuedAt: null),
                        now.AddSeconds(300)
                    )
                )
        );
        var authEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseAuth = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new BlockingDenyAuthorizer(authEntered, releaseAuth);
        var options = new RestHostOptions(
            ["https://app.example"],
            validator,
            timeProvider: clock,
            authorizer: authorizer
        );
        var handlerCalls = 0;
        await using var host = await StartTestHostAsync(
            options,
            app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "GET",
                        "v1/items/unary",
                        new OperationDescriptor("v1/items/unary", CallShape.Unary, [], ["member"]),
                        (invocation, _) =>
                        {
                            handlerCalls++;
                            invocation.CompleteUnary(Wires.JsonString("ok"));
                            return ValueTask.CompletedTask;
                        }
                    ),
                    options
                );
            }
        );

        var sending = RestHttp.SendAsync(host.Client, "GET", "/v1/items/unary", "s1");
        await authEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var revoked = await options.RevokeBySubjectAsync("s1", IssuerA);
        Expect.That(revoked == 1, $"revoked={revoked}");
        releaseAuth.TrySetResult();

        var answer = await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Expect.That(answer.Status == 401, $"status={answer.Status}");
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            $"www-auth={answer.Header("WWW-Authenticate")}"
        );
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerCalls == 0, $"handlerCalls={handlerCalls}");
    }

    private sealed class BlockingDenyAuthorizer(
        TaskCompletionSource entered,
        TaskCompletionSource release
    ) : IOpenTransportAuthorizer
    {
        public async ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            _ = principal;
            _ = operation;
            _ = cancellationToken;
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return false;
        }
    }

    private sealed class UncancelableSecondItemEnumerable(
        SessionCodecKind codec,
        TaskCompletionSource secondMoveStarted,
        TaskCompletionSource releaseSecond,
        TaskCompletionSource secondMoveFinished,
        TaskCompletionSource<bool> disposed
    ) : IAsyncEnumerable<ReadOnlyMemory<byte>>
    {
        public IAsyncEnumerator<ReadOnlyMemory<byte>> GetAsyncEnumerator(
            CancellationToken cancellationToken = default
        )
        {
            _ = cancellationToken;
            return new Enumerator(
                codec,
                secondMoveStarted,
                releaseSecond,
                secondMoveFinished,
                disposed
            );
        }

        private sealed class Enumerator(
            SessionCodecKind codec,
            TaskCompletionSource secondMoveStarted,
            TaskCompletionSource releaseSecond,
            TaskCompletionSource secondMoveFinished,
            TaskCompletionSource<bool> disposed
        ) : IAsyncEnumerator<ReadOnlyMemory<byte>>
        {
            private int _step;

            public ReadOnlyMemory<byte> Current { get; private set; }

            public ValueTask<bool> MoveNextAsync()
            {
                if (_step == 0)
                {
                    _step = 1;
                    Current = Wires.Tick(codec, 1);
                    return new ValueTask<bool>(true);
                }

                return AwaitSecondAsync();
            }

            private async ValueTask<bool> AwaitSecondAsync()
            {
                secondMoveStarted.TrySetResult();
                await releaseSecond.Task.ConfigureAwait(false);
                secondMoveFinished.TrySetResult();
                return false;
            }

            public ValueTask DisposeAsync()
            {
                disposed.TrySetResult(secondMoveFinished.Task.IsCompleted);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class WebApplicationHost(WebApplication app, HttpClient client)
        : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class OpenStream(
        HttpResponseMessage response,
        Stream stream,
        FrameStreamReader reader
    ) : IDisposable
    {
        internal FrameStreamReader Reader { get; } = reader;

        public void Dispose()
        {
            Reader.Dispose();
            stream.Dispose();
            response.Dispose();
        }
    }

    private sealed class FrameStreamReader(Stream stream) : IDisposable
    {
        private readonly byte[] _scratch = new byte[4096];
        private byte[] _buffer = [];
        private int _offset;
        private int _count;

        internal async Task<SessionFrame?> ReadNextAsync()
        {
            while (true)
            {
                if (_count > 0)
                {
                    var reason = FrameCodec.TryRead(
                        _buffer.AsSpan(_offset, _count),
                        SessionTransportKind.WebSocket,
                        SessionLimits.MessagePayload,
                        out var frame,
                        out var consumed
                    );
                    if (reason == FrameReason.None && frame is not null)
                    {
                        var copied = frame.Payload.ToArray();
                        _offset += consumed;
                        _count -= consumed;
                        return new SessionFrame(frame.Type, copied);
                    }

                    Expect.That(reason == FrameReason.UnderRead, "frame read: " + reason);
                }

                var read = await stream.ReadAsync(_scratch).ConfigureAwait(false);
                if (read == 0)
                {
                    Expect.That(_count == 0, "truncated frame at EOF");
                    return null;
                }

                var next = new byte[_count + read];
                if (_count > 0)
                {
                    Buffer.BlockCopy(_buffer, _offset, next, 0, _count);
                }

                Buffer.BlockCopy(_scratch, 0, next, _count, read);
                _buffer = next;
                _offset = 0;
                _count = next.Length;
            }
        }

        public void Dispose()
        {
            _buffer = [];
            _offset = 0;
            _count = 0;
        }
    }

    private sealed class RecordingLifetimeFeature : IHttpRequestLifetimeFeature, IDisposable
    {
        private readonly CancellationTokenSource _aborted = new();
        private int _abortCount;

        public CancellationToken RequestAborted
        {
            get => _aborted.Token;
            set => _ = value;
        }

        internal int AbortCount => Volatile.Read(ref _abortCount);

        public void Abort()
        {
            Interlocked.Increment(ref _abortCount);
            _aborted.Cancel();
        }

        public void Dispose() => _aborted.Dispose();
    }

    private sealed class TrackingResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = StatusCodes.Status200OK;

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted { get; internal set; }

        public void OnStarting(Func<object, Task> callback, object state)
        {
            _ = callback;
            _ = state;
        }

        public void OnCompleted(Func<object, Task> callback, object state)
        {
            _ = callback;
            _ = state;
        }
    }

    private sealed class BlockingWriteStream(
        int blockOnWriteNumber,
        TaskCompletionSource blocked,
        TrackingResponseFeature responseFeature
    ) : Stream
    {
        private int _writeCount;

        internal int WriteCount => Volatile.Read(ref _writeCount);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            responseFeature.HasStarted = true;
            var writeNumber = Interlocked.Increment(ref _writeCount);
            if (writeNumber == blockOnWriteNumber)
            {
                blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _utcNow.UtcTicks;
            }
        }

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            ArgumentNullException.ThrowIfNull(callback);
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        internal void Advance(TimeSpan delta)
        {
            var fire = new List<(TimerCallback Callback, object? State)>();
            lock (_gate)
            {
                _utcNow += delta;
                foreach (var timer in _timers)
                {
                    timer.CollectDue(_utcNow, fire);
                }
            }

            foreach (var (callback, state) in fire)
            {
                callback(state);
            }
        }

        private sealed class ManualTimer(
            ManualTimeProvider provider,
            TimerCallback callback,
            object? state
        ) : ITimer
        {
            private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(
                uint.MaxValue - 1
            );
            private DateTimeOffset? _due;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (provider._gate)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    if (
                        dueTime != Timeout.InfiniteTimeSpan
                        && (dueTime < TimeSpan.Zero || dueTime > LongestWait)
                    )
                    {
                        throw new ArgumentOutOfRangeException(nameof(dueTime));
                    }

                    _period = period;
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        _due = null;
                        return true;
                    }

                    _due =
                        provider._utcNow
                        + TimeSpan.FromTicks(
                            dueTime.Ticks
                                / TimeSpan.TicksPerMillisecond
                                * TimeSpan.TicksPerMillisecond
                        );
                    return true;
                }
            }

            internal void CollectDue(
                DateTimeOffset now,
                List<(TimerCallback Callback, object? State)> fire
            )
            {
                if (_disposed || _due is not { } due || due > now)
                {
                    return;
                }

                fire.Add((callback, state));
                if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
                {
                    _due = null;
                }
                else
                {
                    _due = now + _period;
                }
            }

            public void Dispose()
            {
                lock (provider._gate)
                {
                    _disposed = true;
                    _due = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
