using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using W6OP.CallParser;

namespace CallParserUnitTest
{
    /// <summary>
    /// A fake QRZ.com service that returns prepared XML replies in order
    /// and records what was asked. No network or credentials needed.
    /// </summary>
    internal class FakeQrzService : IQrzService
    {
        private readonly Queue<string> sessionReplies;
        private readonly Queue<string> lookupReplies;
        private readonly object sync = new object();

        public List<string> LookupKeys { get; } = new List<string>();
        public List<string> LookupCalls { get; } = new List<string>();
        public int LogonCount { get; private set; }

        private readonly Func<string, string, string> lookupResponder;

        public FakeQrzService(IEnumerable<string> sessionReplies, IEnumerable<string> lookupReplies = null)
        {
            this.sessionReplies = new Queue<string>(sessionReplies);
            this.lookupReplies = new Queue<string>(lookupReplies ?? Enumerable.Empty<string>());
        }

        /// <summary>
        /// Lookup replies chosen by (call, session key) instead of in order.
        /// </summary>
        public FakeQrzService(IEnumerable<string> sessionReplies, Func<string, string, string> lookupResponder)
            : this(sessionReplies)
        {
            this.lookupResponder = lookupResponder;
        }

        public string RequestSessionKey(string userId, string password)
        {
            lock (sync)
            {
                LogonCount++;
                if (sessionReplies.Count == 0)
                {
                    throw new InvalidOperationException("Unexpected logon request.");
                }
                return sessionReplies.Dequeue();
            }
        }

        public string RequestCallSign(string callSign, string sessionKey)
        {
            lock (sync)
            {
                LookupKeys.Add(sessionKey);
                LookupCalls.Add(callSign);
                if (lookupResponder != null)
                {
                    return lookupResponder(callSign, sessionKey);
                }
                if (lookupReplies.Count == 0)
                {
                    throw new InvalidOperationException("Unexpected lookup request.");
                }
                return lookupReplies.Dequeue();
            }
        }
    }

    /// <summary>
    /// QRZ.com replies used by the tests.
    /// </summary>
    internal static class QrzReplies
    {
        public static string Xml(string content) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\" ?>\r\n" +
            "<QRZDatabase version=\"1.34\" xmlns=\"http://xmldata.qrz.com\">\r\n" +
            content + "\r\n</QRZDatabase>";

        public static string Logon(string key, string subExp = "Thu Dec 31 00:00:00 2026") =>
            Xml($"<Session><Key>{key}</Key><Count>12</Count><SubExp>{subExp}</SubExp></Session>");

        public static string SessionError(string message) =>
            Xml($"<Session><Error>{message}</Error></Session>");

        public static string LookupError(string message, string key = "test-key") =>
            Xml($"<Session><Error>{message}</Error><Key>{key}</Key></Session>");

        public static string Found(string call = "W1ABC", string key = "test-key") =>
            Xml($@"<Callsign>
<call>{call}</call>
<fname>Pat</fname>
<name>Example</name>
<addr2>Boston</addr2>
<state>MA</state>
<county>Suffolk</county>
<country>United States</country>
<dxcc>291</dxcc>
<lat>42.0</lat>
<lon>-71.0</lon>
<grid>FN42</grid>
<geoloc>user</geoloc>
<cqzone>5</cqzone>
<ituzone>8</ituzone>
</Callsign>
<Session><Key>{key}</Key><Count>13</Count></Session>");
    }

    [TestClass]
    public class QrzSessionTests
    {
        private static QrzSession NewSession(FakeQrzService service) =>
            new QrzSession(service, TimeSpan.Zero, TimeSpan.Zero);

        [TestMethod]
        public void SuccessfulLookupReturnsGridAndState()
        {
            var service = new FakeQrzService(new[] { QrzReplies.Logon("test-key") }, new[] { QrzReplies.Found() });
            var session = NewSession(service);

            session.Logon("test-user", "test-password");
            QrzRecord record = session.LookUp("w1abc");

            Assert.IsNotNull(record);
            Assert.AreEqual("W1ABC", record.CallSign);
            Assert.AreEqual("FN42", record.Grid);
            Assert.AreEqual("MA", record.State);
            Assert.AreEqual("Suffolk", record.County);
            Assert.AreEqual("Boston", record.City);
            Assert.AreEqual(291, record.Dxcc);
            Assert.AreEqual("user", record.GeoLocationSource);
            Assert.IsFalse(record.IsSubscriptionLimited);
            CollectionAssert.AreEqual(new[] { "test-key" }, service.LookupKeys);
            CollectionAssert.AreEqual(new[] { "W1ABC" }, service.LookupCalls);
            Assert.IsTrue(session.IsSubscriber);
            Assert.AreEqual("13", session.QrzCount);
        }

        [TestMethod]
        public void SecondLookupComesFromCache()
        {
            var service = new FakeQrzService(new[] { QrzReplies.Logon("test-key") }, new[] { QrzReplies.Found() });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            QrzRecord first = session.LookUp("W1ABC");
            QrzRecord second = session.LookUp("w1abc/p");

            Assert.AreSame(first, second);
            Assert.AreEqual(1, service.LookupCalls.Count);
            Assert.AreEqual(1, session.CacheCount);
        }

        [TestMethod]
        public void NotFoundReturnsNullIsCachedAndDoesNotLogOnAgain()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("test-key") },
                new[] { QrzReplies.LookupError("Not found: W1XYZ") });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            Assert.IsNull(session.LookUp("W1XYZ"));
            Assert.IsNull(session.LookUp("W1XYZ"));
            Assert.AreEqual(1, service.LogonCount);
            Assert.AreEqual(1, service.LookupCalls.Count);
        }

        [TestMethod]
        public void ExpiredSessionLogsOnAgainAndRetries()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("first-key"), QrzReplies.Logon("second-key") },
                new[] { QrzReplies.SessionError("Session Timeout"), QrzReplies.Found(key: "second-key") });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            QrzRecord record = session.LookUp("W1ABC");

            Assert.IsNotNull(record);
            Assert.AreEqual("FN42", record.Grid);
            CollectionAssert.AreEqual(new[] { "first-key", "second-key" }, service.LookupKeys);
            Assert.AreEqual(2, service.LogonCount);
            Assert.IsTrue(session.IsLoggedOn);
        }

        [TestMethod]
        public void ReplyWithoutKeyLogsOnAgainAndRetries()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("first-key"), QrzReplies.Logon("second-key") },
                new[] { QrzReplies.Xml("<Session><Error>Invalid session key</Error></Session>"), QrzReplies.Found(key: "second-key") });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            Assert.IsNotNull(session.LookUp("W1ABC"));
            Assert.AreEqual(2, service.LogonCount);
        }

        [TestMethod]
        public void RenewalTooSoonThrowsTooManyRequests()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("first-key") },
                new[] { QrzReplies.SessionError("Session Timeout") });
            var session = new QrzSession(service, TimeSpan.FromMinutes(5));
            session.Logon("test-user", "test-password");

            var ex = TestHelpers.Throws(() => session.LookUp("W1ABC"));
            Assert.AreEqual(QrzErrorKind.TooManyRequests, ex.Kind);
            Assert.AreEqual(1, service.LogonCount);
        }

        [TestMethod]
        public void FailedLookupIsNotCached()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("test-key") },
                new[] { QrzReplies.LookupError("Unexpected service message"), QrzReplies.Found() });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            TestHelpers.Throws(() => session.LookUp("W1ABC"));
            Assert.IsNotNull(session.LookUp("W1ABC"));
            Assert.AreEqual(2, service.LookupCalls.Count);
        }

        [TestMethod]
        public void TooManyRequestsRetriesOnceAndTellsCaller()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("test-key") },
                new[] { QrzReplies.LookupError("Too many requests"), QrzReplies.Found() });
            var session = NewSession(service);
            var events = new List<QrzRetryEventArgs>();
            session.RetryingAfterTooManyRequests += (sender, e) => events.Add(e);
            session.Logon("test-user", "test-password");

            QrzRecord record = session.LookUp("W1ABC");

            Assert.IsNotNull(record);
            Assert.AreEqual("FN42", record.Grid);
            Assert.AreEqual(2, service.LookupCalls.Count);
            Assert.AreEqual(1, events.Count);
            Assert.AreEqual("W1ABC", events[0].CallSign);
            Assert.AreEqual("Too many requests", events[0].Message);
            Assert.AreEqual(1, session.TooManyRequestsCount);
        }

        [TestMethod]
        public void TooManyRequestsTwiceThrowsAndIsNotCached()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("test-key") },
                new[] { QrzReplies.LookupError("Too many requests"), QrzReplies.LookupError("Too many requests"), QrzReplies.Found() });
            var session = NewSession(service);
            int eventCount = 0;
            session.RetryingAfterTooManyRequests += (sender, e) => eventCount++;
            session.Logon("test-user", "test-password");

            var ex = TestHelpers.Throws(() => session.LookUp("W1ABC"));

            Assert.AreEqual(QrzErrorKind.TooManyRequests, ex.Kind);
            Assert.AreEqual(1, eventCount);
            Assert.AreEqual(2, session.TooManyRequestsCount);
            Assert.IsNotNull(session.LookUp("W1ABC"));
            Assert.AreEqual(3, service.LookupCalls.Count);
        }

        [TestMethod]
        public void Http429FromServiceIsRetried()
        {
            int calls = 0;
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("test-key") },
                (call, key) =>
                {
                    if (++calls == 1)
                    {
                        throw new QrzException(QrzErrorKind.TooManyRequests, "QRZ.com: too many requests (HTTP 429).");
                    }
                    return QrzReplies.Found(call, key);
                });
            var session = NewSession(service);
            int eventCount = 0;
            session.RetryingAfterTooManyRequests += (sender, e) => eventCount++;
            session.Logon("test-user", "test-password");

            Assert.IsNotNull(session.LookUp("W1ABC"));
            Assert.AreEqual(2, calls);
            Assert.AreEqual(1, eventCount);
        }

        [TestMethod]
        public void RetryWaitsForTheDelay()
        {
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("test-key") },
                new[] { QrzReplies.LookupError("Too many requests"), QrzReplies.Found() });
            var session = new QrzSession(service, TimeSpan.Zero, TimeSpan.FromMilliseconds(300));
            session.Logon("test-user", "test-password");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.IsNotNull(session.LookUp("W1ABC"));
            watch.Stop();

            Assert.IsTrue(watch.ElapsedMilliseconds >= 250, "Waited " + watch.ElapsedMilliseconds + " ms");
        }

        [TestMethod]
        public void PauseAfterTooManyRequestsAppliesToOtherLookups()
        {
            bool firstW1ABC = true;
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("test-key") },
                (call, key) =>
                {
                    if (call == "W1ABC" && firstW1ABC)
                    {
                        firstW1ABC = false;
                        return QrzReplies.LookupError("Too many requests");
                    }
                    return QrzReplies.Found(call, key);
                });
            var session = new QrzSession(service, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
            long otherLookupMs = -1;

            // While W1ABC is paused, look up another call on another thread:
            // it must wait for the same pause.
            session.RetryingAfterTooManyRequests += (sender, e) =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Task.Run(() => session.LookUp("W1ABD")).Wait();
                otherLookupMs = watch.ElapsedMilliseconds;
            };
            session.Logon("test-user", "test-password");

            Assert.IsNotNull(session.LookUp("W1ABC"));
            Assert.IsTrue(otherLookupMs >= 400, "Other lookup waited " + otherLookupMs + " ms");

            // Once the pause has passed, lookups go straight through.
            var after = System.Diagnostics.Stopwatch.StartNew();
            Assert.IsNotNull(session.LookUp("W1ABE"));
            Assert.IsTrue(after.ElapsedMilliseconds < 250, "Waited " + after.ElapsedMilliseconds + " ms");
        }

        [TestMethod]
        public void SubscriptionLimitedReplyIsFlagged()
        {
            string limited = QrzReplies.Xml(@"<Callsign>
<call>W1ABC</call>
<fname>Pat</fname>
<name>Example</name>
<addr2>Boston</addr2>
<country>United States</country>
</Callsign>
<Session>
<Key>test-key</Key>
<SubExp>non-subscriber</SubExp>
<Message>A subscription is required to access the complete record.</Message>
</Session>");
            var service = new FakeQrzService(new[] { QrzReplies.Logon("test-key", "non-subscriber") }, new[] { limited });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            QrzRecord record = session.LookUp("W1ABC");

            Assert.IsNotNull(record);
            Assert.IsTrue(record.IsSubscriptionLimited);
            Assert.AreEqual("", record.Grid);
            Assert.AreEqual("", record.State);
            Assert.IsFalse(session.IsSubscriber);
            StringAssert.Contains(session.LastMessage, "subscription");
        }

        [TestMethod]
        public void LookupErrorsAreClassified()
        {
            var cases = new[]
            {
                ("Username/password incorrect", QrzErrorKind.InvalidCredentials),
                ("Password incorrect", QrzErrorKind.InvalidCredentials),
                ("Connection refused", QrzErrorKind.Lockout),
                ("Too many requests", QrzErrorKind.TooManyRequests),
                ("Unexpected service message", QrzErrorKind.Other)
            };

            foreach (var (message, expected) in cases)
            {
                // Two replies: "Too many requests" is retried once.
                var service = new FakeQrzService(new[] { QrzReplies.Logon("test-key") },
                    new[] { QrzReplies.LookupError(message), QrzReplies.LookupError(message) });
                var session = NewSession(service);
                session.Logon("test-user", "test-password");

                var ex = TestHelpers.Throws(() => session.LookUp("W1XYZ"));
                Assert.AreEqual(expected, ex.Kind, message);
                Assert.AreEqual(message, ex.Message);
            }
        }

        [TestMethod]
        public void LockoutClearsSessionKey()
        {
            var service = new FakeQrzService(new[] { QrzReplies.Logon("test-key") }, new[] { QrzReplies.LookupError("Connection refused") });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            TestHelpers.Throws(() => session.LookUp("W1XYZ"));
            Assert.IsFalse(session.IsLoggedOn);
        }

        [TestMethod]
        public void LogonErrorsAreClassified()
        {
            var cases = new[]
            {
                ("Session Timeout", QrzErrorKind.SessionTimeout),
                ("Username/password incorrect", QrzErrorKind.InvalidCredentials),
                ("Password incorrect", QrzErrorKind.InvalidCredentials),
                ("Connection refused", QrzErrorKind.Lockout),
                ("Too many requests", QrzErrorKind.TooManyRequests),
                ("Unexpected service message", QrzErrorKind.Other)
            };

            foreach (var (message, expected) in cases)
            {
                var service = new FakeQrzService(new[] { QrzReplies.SessionError(message) });
                var session = NewSession(service);

                var ex = TestHelpers.Throws(() => session.Logon("test-user", "test-password"));
                Assert.AreEqual(expected, ex.Kind, message);
                Assert.IsFalse(session.IsLoggedOn);
            }
        }

        [TestMethod]
        public void LogonWithoutCredentialsThrows()
        {
            var service = new FakeQrzService(new string[0]);
            var session = NewSession(service);

            var ex = TestHelpers.Throws(() => session.Logon("", ""));
            Assert.AreEqual(QrzErrorKind.InvalidCredentials, ex.Kind);
            Assert.AreEqual(0, service.LogonCount);
        }

        [TestMethod]
        public void LookupBeforeLogonThrowsNotLoggedOn()
        {
            var session = NewSession(new FakeQrzService(new string[0]));

            var ex = TestHelpers.Throws(() => session.LookUp("W1ABC"));
            Assert.AreEqual(QrzErrorKind.NotLoggedOn, ex.Kind);
        }

        [TestMethod]
        public void ReplyThatIsNotXmlThrows()
        {
            var service = new FakeQrzService(new[] { QrzReplies.Logon("test-key") }, new[] { "<html>Service unavailable" });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            var ex = TestHelpers.Throws(() => session.LookUp("W1ABC"));
            Assert.AreEqual(QrzErrorKind.Other, ex.Kind);
        }

        [TestMethod]
        public void ConcurrentLookupsOfOneCallAskQrzOnce()
        {
            var service = new FakeQrzService(new[] { QrzReplies.Logon("test-key") }, new[] { QrzReplies.Found() });
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            Parallel.For(0, 50, _ => Assert.AreEqual("FN42", session.LookUp("W1ABC").Grid));

            Assert.AreEqual(1, service.LookupCalls.Count);
        }

        [TestMethod]
        public void ConcurrentExpiredLookupsLogOnOnce()
        {
            // The old key always times out; the new key works.
            var service = new FakeQrzService(
                new[] { QrzReplies.Logon("first-key"), QrzReplies.Logon("second-key") },
                (call, key) => key == "first-key"
                    ? QrzReplies.SessionError("Session Timeout")
                    : QrzReplies.Found(call, key));
            var session = NewSession(service);
            session.Logon("test-user", "test-password");

            // Different calls so each goes to QRZ; only one new logon should happen.
            string[] calls = Enumerable.Range(0, 20).Select(i => "W1A" + (char)('A' + i)).ToArray();
            Parallel.ForEach(calls, call => Assert.AreEqual(call, session.LookUp(call).CallSign));

            Assert.AreEqual(2, service.LogonCount);
        }

        [TestMethod]
        public void NormalizeCallSignRemovesOperatingSuffixes()
        {
            var cases = new[]
            {
                ("w6op", "W6OP"),
                (" W6OP/P ", "W6OP"),
                ("W6OP/M", "W6OP"),
                ("W6OP/MM", "W6OP"),
                ("W6OP/4P", "W6OP"),
                ("W6OP/QRP", "W6OP"),
                ("W6OP/6", "W6OP"),
                ("/W6OP/", "W6OP"),
                ("KH6/W6OP", "KH6/W6OP"),
                ("W6OP/KH6", "W6OP/KH6"),
                ("", "")
            };

            foreach (var (input, expected) in cases)
            {
                Assert.AreEqual(expected, QrzSession.NormalizeCallSign(input), input);
            }
        }
    }

    internal static class TestHelpers
    {
        /// <summary>
        /// Assert that the action throws a QrzException and return it.
        /// </summary>
        public static QrzException Throws(Action action)
        {
            try
            {
                action();
            }
            catch (QrzException ex)
            {
                return ex;
            }

            Assert.Fail("Expected a QrzException.");
            return null;
        }
    }

    /// <summary>
    /// Tests against the real QRZ.com. They run only when the QRZ_USERID and
    /// QRZ_PASSWORD environment variables are set, and are skipped
    /// (Inconclusive) otherwise. Never put credentials in this file.
    /// Optional QRZ_TEST_CALLS: comma separated calls to look up (default W6OP).
    /// </summary>
    [TestClass]
    public class QrzLiveTests
    {
        public TestContext TestContext { get; set; }

        [TestMethod]
        [TestCategory("LiveQrz")]
        public void LiveLogonAndLookup()
        {
            string userId = Environment.GetEnvironmentVariable("QRZ_USERID");
            string password = Environment.GetEnvironmentVariable("QRZ_PASSWORD");

            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(password))
            {
                Assert.Inconclusive("Set QRZ_USERID and QRZ_PASSWORD to run the live QRZ.com test.");
            }

            string calls = Environment.GetEnvironmentVariable("QRZ_TEST_CALLS");
            if (string.IsNullOrWhiteSpace(calls))
            {
                calls = "W6OP";
            }

            var session = new QrzSession();
            session.Logon(userId, password);

            Assert.IsTrue(session.IsLoggedOn);
            TestContext.WriteLine($"Subscription: {session.SubscriptionExpires}  QRZ count: {session.QrzCount}");

            foreach (string call in calls.Split(',').Select(c => c.Trim()).Where(c => c.Length > 0))
            {
                QrzRecord record = session.LookUp(call);
                if (record == null)
                {
                    TestContext.WriteLine($"{call}: not found");
                    continue;
                }

                TestContext.WriteLine(
                    $"{call}: call={record.CallSign} grid={record.Grid} state={record.State} county={record.County} " +
                    $"country={record.Country} dxcc={record.Dxcc} geoloc={record.GeoLocationSource} " +
                    $"limited={record.IsSubscriptionLimited} message={record.Message}");
            }
        }
    }
}
