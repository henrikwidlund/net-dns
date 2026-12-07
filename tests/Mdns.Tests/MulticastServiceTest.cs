using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Makaretu.Dns;

using Microsoft.Extensions.Logging;

namespace Makaretu.Mdns;

[ParallelLimiter<SingleTestRateLimit>]
public class MulticastServiceTest
{
    [Test]
    public async Task Can_Create()
    {
        var mdns = new MulticastService();

        await Assert.That(mdns).IsNotNull();
        await Assert.That(mdns.IgnoreDuplicateMessages).IsTrue();
    }

    [Test]
    public async Task StartTwice_DiscoversTwice()
    {
        using var mdns = new MulticastService();
        var count = 0;
        mdns.NetworkInterfaceDiscovered = _ =>
        {
            count++;
            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        mdns.Stop();

        // Each Start sees all interfaces as new.
        await Assert.That(count).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task Stop_Dispose_WithoutStart()
    {
        var mdns = new MulticastService();

        await Assert.That(() =>
        {
            mdns.Stop();
            mdns.Dispose();
        }).ThrowsNothing();
    }

    [Test]
    public async Task StartStopStart_DiscoversAgain()
    {
        using var mdns = new MulticastService();
        var first = 0;
        var second = 0;

        mdns.NetworkInterfaceDiscovered = _ =>
        {
            first++;
            return Task.CompletedTask;
        };
        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        mdns.Stop();

        mdns.NetworkInterfaceDiscovered = _ =>
        {
            second++;
            return Task.CompletedTask;
        };
        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        mdns.Stop();

        await Assert.That(first).IsGreaterThanOrEqualTo(1);
        await Assert.That(second).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task Stop_InDiscoveredHandler()
    {
        using var mdns = new MulticastService();
        var called = false;
        mdns.NetworkInterfaceDiscovered = _ =>
        {
            called = true;
            mdns.Stop();
            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(called).IsTrue();
        await Assert.That(mdns.NetworkInterfaceDiscovered).IsNull();
    }

    [Test]
    public async Task StartStop()
    {
        await Assert.That((Func<Task>)Action).IsCompletedSuccessfully();
        return;

        static async Task Action()
        {
            var mdns = new MulticastService();
            await mdns.Start(TestContext.Current!.Execution.CancellationToken);
            mdns.Stop();
        }
    }

    [Test]
    public async Task SendQuery()
    {
        var ready = new TaskCompletionSource<bool>();
        var done = new TaskCompletionSource<bool>();
        Message msg = null;

        using var mdns = new MulticastService();
        mdns.NetworkInterfaceDiscovered += _ =>
        {
            ready.SetResult(true);
            return Task.CompletedTask;
        };

        mdns.QueryReceived += async e =>
        {
            if ("some-service.local" == e.Message.Questions[0].Name)
            {
                msg = e.Message;
                await Assert.That(e.IsLegacyUnicast).IsFalse();
                done.SetResult(true);
            }
        };

        try
        {
            await mdns.Start(TestContext.Current!.Execution.CancellationToken);
            await Assert.That(ready.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("ready timeout");

            await mdns.SendQuery("some-service.local");
            await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("query timeout");
            await Assert.That(msg.Questions[0].Name).IsEquatableOrEqualTo("some-service.local");
            await Assert.That(msg.Questions[0].Class).IsEqualTo(DnsClass.IN);
        }
        finally
        {
            mdns.Stop();
        }
    }

    [Test]
    public async Task SendUnicastQuery()
    {
        var ready = new TaskCompletionSource<bool>();
        var done = new TaskCompletionSource<bool>();
        Message msg = null;

        using var mdns = new MulticastService();
        mdns.NetworkInterfaceDiscovered += _ =>
        {
            ready.SetResult(true);
            return Task.CompletedTask;
        };

        mdns.QueryReceived += e =>
        {
            msg = e.Message;
            done.SetResult(true);
            return Task.CompletedTask;
        };

        try
        {
            await mdns.Start(TestContext.Current!.Execution.CancellationToken);
            await Assert.That(ready.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("ready timeout");

            await mdns.SendUnicastQuery("some-service.local");
            await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("query timeout");
            await Assert.That(msg.Questions[0].Name).IsEquatableOrEqualTo("some-service.local");
            await Assert.That(msg.Questions[0].Class).IsEqualTo(DnsClass.IN + 0x8000);
        }
        finally
        {
            mdns.Stop();
        }
    }

    [Test]
    public async Task ReceiveAnswer()
    {
        var service = $"{Guid.NewGuid()}.local";
        var done = new TaskCompletionSource<bool>();
        Message response = null;

        using var mdns = new MulticastService();
        mdns.NetworkInterfaceDiscovered += _ => mdns.SendQuery(service);
        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Answers.Add(new ARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("127.1.1.1")
                });
                await mdns.SendAnswer(res);
            }
        };

        mdns.AnswerReceived += e =>
        {
            var msg = e.Message;
            if (msg.Answers.Any(answer => answer.Name == service))
            {
                response = msg;
                done.SetResult(true);
            }

            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("answer timeout");
        await Assert.That(response).IsNotNull();
        await Assert.That(response.IsResponse).IsTrue();
        await Assert.That(response.Status).IsEqualTo(MessageStatus.NoError);
        await Assert.That(response.AA).IsTrue();
        var a = (ARecord)response.Answers[0];
        await Assert.That(a.Address).IsEqualTo(IPAddress.Parse("127.1.1.1"));
    }

    [Test]
    public async Task ReceiveLegacyUnicastAnswer()
    {
        var service = $"{Guid.NewGuid()}.local";
        var ready = new TaskCompletionSource<bool>();

        var query = new Message();
        query.Questions.Add(new Question
        {
            Name = service,
            Type = DnsType.A
        });

        var packet = query.ToByteArray();
        using var client = new UdpClient();
        MulticastService.IncludeLoopbackInterfaces = true;
        using var mdns = new MulticastService();
        mdns.NetworkInterfaceDiscovered += _ =>
        {
            ready.SetResult(true);
            return Task.CompletedTask;
        };

        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Answers.Add(new ARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("127.1.1.1")
                });
                await mdns.SendAnswer(res, e);
            }
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(ready.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("ready timeout");
        MulticastService.IncludeLoopbackInterfaces = false;
        await client.SendAsync(packet, packet.Length, "224.0.0.251", 5353);

        using CancellationTokenSource cts = new(5000);
        var r = await client.ReceiveAsync(cts.Token);

        var response = new Message();
        response.Read(r.Buffer, 0, r.Buffer.Length);
        await Assert.That(response.IsResponse).IsTrue();
        await Assert.That(response.Status).IsEqualTo(MessageStatus.NoError);
        await Assert.That(response.AA).IsTrue();
        await Assert.That(response.Questions.Count).IsEqualTo(1);
        var a = (ARecord)response.Answers[0];
        await Assert.That(a.Address).IsEqualTo(IPAddress.Parse("127.1.1.1"));
        await Assert.That(a.Name).IsEquatableOrEqualTo(service);
        await Assert.That(a.TTL).IsEqualTo(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task ReceiveAnswer_IPv4()
    {
        var service = $"{Guid.NewGuid()}.local";
        var done = new TaskCompletionSource<bool>();
        Message response = null;

        using var mdns = new MulticastService();
        mdns.UseIpv4 = true;
        mdns.UseIpv6 = false;
        mdns.NetworkInterfaceDiscovered += _ => mdns.SendQuery(service);
        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Answers.Add(new ARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("127.1.1.1")
                });
                await mdns.SendAnswer(res);
            }
        };

        mdns.AnswerReceived += e =>
        {
            var msg = e.Message;
            if (msg.Answers.Any(answer => answer.Name == service))
            {
                response = msg;
                done.SetResult(true);
            }

            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("answer timeout");
        await Assert.That(response).IsNotNull();
        await Assert.That(response.IsResponse).IsTrue();
        await Assert.That(response.Status).IsEqualTo(MessageStatus.NoError);
        await Assert.That(response.AA).IsTrue();
        var a = (ARecord)response.Answers[0];
        await Assert.That(a.Address).IsEqualTo(IPAddress.Parse("127.1.1.1"));
    }

    [Test]
    public async Task ReceiveAnswer_IPv6()
    {
        if (!Socket.OSSupportsIPv6)
            return;

        var service = $"{Guid.NewGuid()}.local";
        var done = new TaskCompletionSource<bool>();
        Message response = null;
        MulticastService.IncludeLoopbackInterfaces = true;
        using var mdns = new MulticastService();
        if (!MulticastService.GetNetworkInterfaces().Any())
            return;
        mdns.UseIpv4 = false;
        mdns.UseIpv6 = true;
        mdns.NetworkInterfaceDiscovered += async _ =>
        {
            await mdns.SendQuery(service);
            MulticastService.IncludeLoopbackInterfaces = false;
        };

        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Answers.Add(new AAAARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("::1")
                });
                await mdns.SendAnswer(res);
            }
        };

        mdns.AnswerReceived += e =>
        {
            var msg = e.Message;
            if (msg.Answers.Any(answer => answer.Name == service))
            {
                response = msg;
                done.SetResult(true);
            }

            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("answer timeout");
        await Assert.That(response).IsNotNull();
        await Assert.That(response.IsResponse).IsTrue();
        await Assert.That(response.Status).IsEqualTo(MessageStatus.NoError);
        await Assert.That(response.AA).IsTrue();
        var a = (AAAARecord)response.Answers[0];
        await Assert.That(a.Address).IsEqualTo(IPAddress.Parse("::1"));
    }

    [Test]
    public async Task ReceiveErrorAnswer()
    {
        var service = $"{Guid.NewGuid()}.local";
        var done = new TaskCompletionSource<bool>();

        using var mdns = new MulticastService();
        mdns.NetworkInterfaceDiscovered += _ => mdns.SendQuery(service);
        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Status = MessageStatus.Refused;
                res.Answers.Add(new ARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("127.1.1.1")
                });
                await mdns.SendAnswer(res);
            }
        };

        mdns.AnswerReceived += e =>
        {
            var msg = e.Message;
            if (msg.Answers.Any(a => a.Name == service))
            {
                done.SetResult(true);
            }

            return Task.CompletedTask;
        };

        try
        {
            await mdns.Start(TestContext.Current!.Execution.CancellationToken);
            await Assert.That(() => done.Task.WaitAsync(TimeSpan.FromSeconds(0.5))).Throws<TimeoutException>().Because("answer was not ignored");
        }
        finally
        {
            mdns.Stop();
        }
    }

    [Test]
    public async Task Nics()
    {
        var done = new TaskCompletionSource<bool>();
        using var mdns = new MulticastService();
        IEnumerable<NetworkInterface> nics = null;
        mdns.NetworkInterfaceDiscovered += e =>
        {
            nics = e.NetworkInterfaces;
            done.SetResult(true);

            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        try
        {
            await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("timeout");
            await Assert.That(nics.Any()).IsTrue();
        }
        finally
        {
            mdns.Stop();
        }
    }

    [Test]
    public async Task SendQuery_TooBig()
    {
        var done = new TaskCompletionSource<bool>();
        using var mdns = new MulticastService();
        mdns.NetworkInterfaceDiscovered += _ =>
        {
            done.SetResult(true);
            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        try
        {
            await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("no nic");

            var query = new Message();
            query.Questions.Add(new Question { Name = "foo.bar.org" });
            query.AdditionalRecords.Add(new NULLRecord { Name = "foo.bar.org", Data = new byte[9000] });
            await ExceptionAssert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            {
                await mdns.SendQuery(query);
            });
        }
        finally
        {
            mdns.Stop();
        }
    }

    [Test]
    public async Task SendAnswer_TooBig()
    {
        var done = new TaskCompletionSource<bool>();
        using var mdns = new MulticastService();
        mdns.NetworkInterfaceDiscovered += _ =>
        {
            done.SetResult(true);
            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        try
        {
            await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("no nic");
            var answer = new Message();
            answer.Answers.Add(new ARecord { Name = "foo.bar.org", Address = IPAddress.Loopback });
            answer.Answers.Add(new NULLRecord { Name = "foo.bar.org", Data = new byte[9000] });
            await ExceptionAssert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            {
                await mdns.SendAnswer(answer);
            });
        }
        finally
        {
            mdns.Stop();
        }
    }

    [Test]
    public async Task Multiple_Services()
    {
        var service = $"{Guid.NewGuid()}.local";
        var done = new TaskCompletionSource<bool>();
        Message response = null;

        using var a = new MulticastService();
        a.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                var addresses = MulticastService.GetIPAddresses()
                    .Where(static ip => ip.AddressFamily == AddressFamily.InterNetwork);

                foreach (var address in addresses)
                {
                    res.Answers.Add(new ARecord
                    {
                        Name = service,
                        Address = address
                    });
                }

                await a.SendAnswer(res);
            }
        };

        using var b = new MulticastService();
        b.NetworkInterfaceDiscovered += _ => b.SendQuery(service);
        b.AnswerReceived += e =>
        {
            var msg = e.Message;
            if (msg.Answers.Any(ans => ans.Name == service))
            {
                response = msg;
                done.SetResult(true);
            }

            return Task.CompletedTask;
        };

        try
        {
            await a.Start(TestContext.Current!.Execution.CancellationToken);
            await b.Start(TestContext.Current!.Execution.CancellationToken);

            await Assert.That(done.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("answer timeout");
            await Assert.That(response).IsNotNull();
            await Assert.That(response.IsResponse).IsTrue();
            await Assert.That(response.Status).IsEqualTo(MessageStatus.NoError);
            await Assert.That(response.AA).IsTrue();
            await Assert.That(response.Answers.Count).IsNotEqualTo(0);
        }
        finally
        {
            b.Stop();
            a.Stop();
        }
    }

    [Test]
    public async Task IPAddresses()
    {
        var addresses = MulticastService.GetIPAddresses().ToArray();
        await Assert.That(addresses.Length).IsNotEqualTo(0);
    }

    [Test]
    public async Task Disposable()
    {
        using (var mdns = new MulticastService())
            await Assert.That(mdns).IsNotNull();

        using (var mdns = new MulticastService())
        {
            await Assert.That(mdns).IsNotNull();
            await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        }
    }

    [Test]
    public async Task Resolve()
    {
        var service = $"{Guid.NewGuid()}.local";
        var query = new Message();
        query.Questions.Add(new Question { Name = service, Type = DnsType.ANY });
        using var cancellation = new CancellationTokenSource(2000);

        using var mdns = new MulticastService();
        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Answers.Add(new ARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("127.1.1.1")
                });
                await mdns.SendAnswer(res);
            }
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        var response = await mdns.ResolveAsync(query, cancellation.Token);

        await Assert.That(response).IsNotNull().Because("no response");
        await Assert.That(response.IsResponse).IsTrue();
        await Assert.That(response.Status).IsEqualTo(MessageStatus.NoError);
        await Assert.That(response.AA).IsTrue();
        var a = (ARecord)response.Answers[0];
        await Assert.That(a.Address).IsEqualTo(IPAddress.Parse("127.1.1.1"));
    }

    [Test]
    public async Task Resolve_NoAnswer()
    {
        var service = $"{Guid.NewGuid()}.local";
        var query = new Message();
        query.Questions.Add(new Question { Name = service, Type = DnsType.ANY });
        using var cancellation = new CancellationTokenSource(500);

        using var mdns = new MulticastService();
        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        await ExceptionAssert.ThrowsAsync<TaskCanceledException>(async () =>
        {
            await mdns.ResolveAsync(query, cancellation.Token);
        });
    }

    [Test]
    public async Task DuplicateResponse()
    {
        var service = $"{Guid.NewGuid()}.local";
        using var mdns = new MulticastService();
        var answerCount = 0;
        mdns.NetworkInterfaceDiscovered += async _ =>
        {
            await mdns.SendQuery(service);
            await Task.Delay(250, TestContext.Current!.Execution.CancellationToken);
            await mdns.SendQuery(service);
        };

        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Answers.Add(new ARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("127.1.1.1")
                });
                await mdns.SendAnswer(res);
            }
        };

        mdns.AnswerReceived += e =>
        {
            var msg = e.Message;
            if (msg.Answers.Any(answer => answer.Name == service))
                ++answerCount;

            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        await Task.Delay(1000, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(answerCount).IsEqualTo(1);
    }

    [Test]
    public async Task NoDuplicateResponse()
    {
        var service = $"{Guid.NewGuid()}.local";

        using var mdns = new MulticastService();
        var answerCount = 0;
        mdns.NetworkInterfaceDiscovered += async _ =>
        {
            await mdns.SendQuery(service);
            await Task.Delay(250, TestContext.Current!.Execution.CancellationToken);
            await mdns.SendQuery(service);
        };

        mdns.QueryReceived += async e =>
        {
            var msg = e.Message;
            if (msg.Questions.Any(q => q.Name == service))
            {
                var res = msg.CreateResponse();
                res.Answers.Add(new ARecord
                {
                    Name = service,
                    Address = IPAddress.Parse("127.1.1.1")
                });

                await mdns.SendAnswer(res, checkDuplicate: false);
            }
        };

        mdns.AnswerReceived += e =>
        {
            var msg = e.Message;
            if (msg.Answers.Any(answer => answer.Name == service))
                ++answerCount;

            return Task.CompletedTask;
        };

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);
        await Task.Delay(2000, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(answerCount).IsEqualTo(1);

        await mdns.SendQuery(service);
        await Task.Delay(2000, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(answerCount).IsEqualTo(2);
    }

    [Test]
    public async Task Multiple_Listeners()
    {
        var ready1 = new TaskCompletionSource<bool>();
        var ready2 = new TaskCompletionSource<bool>();
        using var mdns1 = new MulticastService();
        using var mdns2 = new MulticastService();
        mdns1.NetworkInterfaceDiscovered += _ =>
        {
            ready1.SetResult(true);
            return Task.CompletedTask;
        };

        await mdns1.Start(TestContext.Current!.Execution.CancellationToken);

        mdns2.NetworkInterfaceDiscovered += _ =>
        {
            ready2.SetResult(true);
            return Task.CompletedTask;
        };

        await mdns2.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(ready1.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("ready1 timeout");
        await Assert.That(ready2.Task.WaitAsync(TimeSpan.FromSeconds(1))).IsTrue().Because("ready2 timeout");
    }

    [Test]
    public async Task MalformedMessage()
    {
        byte[] malformedMessage = null;
        using var mdns = new MulticastService();
        mdns.MalformedMessage += e =>
        {
            malformedMessage = e;
            return Task.CompletedTask;
        };

        var msg = new byte[] { 0xff };
        var endPoint = new IPEndPoint(IPAddress.Loopback, 5353);
        var udp = new UdpReceiveResult(msg, endPoint);
        await mdns.OnDnsMessage(udp);

        await Assert.That(malformedMessage).IsEqualTo(msg);
    }

    [Test]
    public async Task Start_AfterDispose_Throws()
    {
        var mdns = new MulticastService();
        mdns.Dispose();

        await Assert.That(() => mdns.Start(TestContext.Current!.Execution.CancellationToken)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task Dispose_InDiscoveredHandler_StartThrows()
    {
        var mdns = new MulticastService();
        try
        {
            var called = false;
            mdns.NetworkInterfaceDiscovered = _ =>
            {
                called = true;
                mdns.Dispose();
                return Task.CompletedTask;
            };

            await mdns.Start(TestContext.Current!.Execution.CancellationToken);

            await Assert.That(called).IsTrue();
            await Assert.That(() => mdns.Start(TestContext.Current!.Execution.CancellationToken)).Throws<ObjectDisposedException>();
        }
        finally
        {
            mdns.Dispose();
        }
    }

    [Test]
    public async Task DiscoveredHandlerError_IsLogged()
    {
        var factory = new RecordingLoggerFactory();
        using var mdns = new MulticastService(loggerFactory: factory);
        mdns.NetworkInterfaceDiscovered = _ => throw new InvalidOperationException("test");

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(factory.EventIds).Contains(18);
    }

    [Test]
    public async Task StopInFilter_NoDiscovered_NextStartWorks()
    {
        MulticastService mdns = null;
        var stopInFilter = true;
        var discovered = 0;

        // ReSharper disable AccessToModifiedClosure
        mdns = new MulticastService(nics =>
        {
            if (stopInFilter)
            {
                mdns!.Stop();
                // Stop clears the handler. Set it again, so that only the session check stops the event.
                mdns.NetworkInterfaceDiscovered = CountHandler;
            }

            return nics;
        });
        // ReSharper restore AccessToModifiedClosure
        using var disposable = mdns;
        mdns.NetworkInterfaceDiscovered = CountHandler;

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(discovered).IsEqualTo(0);

        stopInFilter = false;
        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(discovered).IsGreaterThanOrEqualTo(1);
        return;

        Task CountHandler(NetworkInterfaceEventArgs _)
        {
            discovered++;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task FilterThrows_Logged_NextStartWorks()
    {
        var factory = new RecordingLoggerFactory();
        var fail = true;
        // ReSharper disable once AccessToModifiedClosure
        using var mdns = new MulticastService(nics => fail ? throw new InvalidOperationException("test") : nics, factory);
        var discovered = 0;
        mdns.NetworkInterfaceDiscovered = CountHandler;

        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(factory.EventIds).Contains(8);
        await Assert.That(discovered).IsEqualTo(0);

        fail = false;
        await mdns.Start(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(discovered).IsGreaterThanOrEqualTo(1);
        return;

        Task CountHandler(NetworkInterfaceEventArgs _)
        {
            discovered++;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task StopStart_InDiscoveredHandler()
    {
        var mdns = new MulticastService();
        try
        {
            var restarted = false;
            var discoveredAgain = false;
            mdns.NetworkInterfaceDiscovered = async _ =>
            {
                if (restarted)
                    return;

                restarted = true;
                mdns.Stop();
                mdns.NetworkInterfaceDiscovered = _ =>
                {
                    discoveredAgain = true;
                    return Task.CompletedTask;
                };
                await mdns.Start(TestContext.Current!.Execution.CancellationToken);
            };

            await mdns.Start(TestContext.Current!.Execution.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10));

            await Assert.That(restarted).IsTrue();
            await Assert.That(discoveredAgain).IsTrue();
        }
        finally
        {
            mdns.Dispose();
        }
    }

    [Test]
    public async Task Logger_IsUsed()
    {
        var factory = new RecordingLoggerFactory();
        using var mdns = new MulticastService(loggerFactory: factory);

        await mdns.OnDnsMessage(new UdpReceiveResult([0xff], new IPEndPoint(IPAddress.Loopback, 5353)));

        await Assert.That(factory.EventIds).Contains(9);
    }

    [Test]
    public async Task CompareNetworkInterfaces_AddressRemoved()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a", "10.0.0.1", "fe80::1")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("a", "10.0.0.1")];

        await Assert.That(MulticastService.CompareNetworkInterfaces(known, current, [], [])).IsTrue();
    }

    [Test]
    public async Task CompareNetworkInterfaces_ScopeIdChanged()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a", "fe80::1%1")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("a", "fe80::1%2")];

        await Assert.That(MulticastService.CompareNetworkInterfaces(known, current, [], [])).IsTrue();
    }

    [Test]
    public async Task CompareNetworkInterfaces_NoChange()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a"), Nic("b")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("a"), Nic("b")];
        List<NetworkInterface> added = [];
        List<NetworkInterface> removed = [];

        await Assert.That(MulticastService.CompareNetworkInterfaces(known, current, added, removed)).IsFalse();

        await Assert.That(added).IsEmpty();
        await Assert.That(removed).IsEmpty();
    }

    [Test]
    public async Task CompareNetworkInterfaces_SingleUnchanged()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("a")];
        List<NetworkInterface> added = [];
        List<NetworkInterface> removed = [];

        await Assert.That(MulticastService.CompareNetworkInterfaces(known, current, added, removed)).IsFalse();

        await Assert.That(added).IsEmpty();
        await Assert.That(removed).IsEmpty();
    }

    [Test]
    public async Task CompareNetworkInterfaces_AddedAndRemoved()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a"), Nic("b")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("b"), Nic("c")];
        List<NetworkInterface> added = [];
        List<NetworkInterface> removed = [];

        await Assert.That(MulticastService.CompareNetworkInterfaces(known, current, added, removed)).IsTrue();

        await Assert.That(added.Select(static n => n.Id)).IsEquivalentTo(["c"]);
        await Assert.That(removed.Select(static n => n.Id)).IsEquivalentTo(["a"]);
    }

    [Test]
    public async Task CompareNetworkInterfaces_FromAndToEmpty()
    {
        List<MulticastService.NetworkInterfaceState> nics = [Nic("a"), Nic("b")];
        List<NetworkInterface> added = [];
        List<NetworkInterface> removed = [];

        await Assert.That(MulticastService.CompareNetworkInterfaces([], nics, added, removed)).IsTrue();

        await Assert.That(added.Select(static n => n.Id)).IsEquivalentTo(["a", "b"]);
        await Assert.That(removed).IsEmpty();

        added.Clear();
        await Assert.That(MulticastService.CompareNetworkInterfaces(nics, [], added, removed)).IsTrue();

        await Assert.That(added).IsEmpty();
        await Assert.That(removed.Select(static n => n.Id)).IsEquivalentTo(["a", "b"]);
    }

    [Test]
    public async Task CompareNetworkInterfaces_AllReplaced()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("b")];
        List<NetworkInterface> added = [];
        List<NetworkInterface> removed = [];

        await Assert.That(MulticastService.CompareNetworkInterfaces(known, current, added, removed)).IsTrue();

        await Assert.That(added.Select(static n => n.Id)).IsEquivalentTo(["b"]);
        await Assert.That(removed.Select(static n => n.Id)).IsEquivalentTo(["a"]);
    }

    [Test]
    public async Task CompareNetworkInterfaces_IdIsCaseSensitive()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("A")];
        List<NetworkInterface> added = [];
        List<NetworkInterface> removed = [];

        await Assert.That(MulticastService.CompareNetworkInterfaces(known, current, added, removed)).IsTrue();

        await Assert.That(added.Select(static n => n.Id)).IsEquivalentTo(["A"]);
        await Assert.That(removed.Select(static n => n.Id)).IsEquivalentTo(["a"]);
    }

    [Test]
    public async Task CompareNetworkInterfaces_AddressChanged()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a", "10.0.0.1")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("a", "10.0.0.2")];
        List<NetworkInterface> added = [];
        List<NetworkInterface> removed = [];

        var changed = MulticastService.CompareNetworkInterfaces(known, current, added, removed);

        await Assert.That(changed).IsTrue();
        await Assert.That(added).IsEmpty();
        await Assert.That(removed).IsEmpty();
    }

    [Test]
    public async Task CompareNetworkInterfaces_AddressOrderIgnored()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a", "10.0.0.1", "fe80::1")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("a", "fe80::1", "10.0.0.1")];

        var changed = MulticastService.CompareNetworkInterfaces(known, current, [], []);

        await Assert.That(changed).IsFalse();
    }

    [Test]
    public async Task CompareNetworkInterfaces_AddressAdded()
    {
        List<MulticastService.NetworkInterfaceState> known = [Nic("a", "10.0.0.1")];
        List<MulticastService.NetworkInterfaceState> current = [Nic("a", "10.0.0.1", "fe80::1")];

        var changed = MulticastService.CompareNetworkInterfaces(known, current, [], []);

        await Assert.That(changed).IsTrue();
    }

    private static MulticastService.NetworkInterfaceState Nic(string id, params string[] addresses) =>
        new(new FakeNic(id), Array.ConvertAll(addresses, IPAddress.Parse));

    private sealed class FakeNic(string id) : NetworkInterface
    {
        public override string Id => id;
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<int> EventIds { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter) => EventIds.Enqueue(eventId.Id);
    }
}
