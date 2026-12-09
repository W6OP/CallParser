/*
 QrzSession.cs
 CallParser

 Created by Peter Bourget on 12/9/26.
 Copyright © 2026 Peter Bourget W6OP. All rights reserved.

 Description: Owns the QRZ.com session key and credentials, logs on again
 when the key expires, and caches lookups for the life of the object.
 Safe to call from several threads at once.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace W6OP.CallParser
{
    public class QrzSession
    {
        private readonly IQrzService qrzService;
        private readonly TimeSpan minimumRenewalInterval;
        private readonly object logonLock = new object();

        // Cached lookups. A null record means QRZ.com said "not found".
        private readonly ConcurrentDictionary<string, Lazy<QrzRecord>> cache =
            new ConcurrentDictionary<string, Lazy<QrzRecord>>(StringComparer.OrdinalIgnoreCase);

        private volatile string sessionKey;
        private string userId = "";
        private string password = "";
        private DateTime lastLogonTime = DateTime.MinValue;

        private static readonly HashSet<string> OperationalSuffixes =
            new HashSet<string> { "P", "M", "MM", "AM", "QRP", "R", "PM", "QRPP" };

        /// <summary>
        /// Create a session that talks to QRZ.com.
        /// </summary>
        public QrzSession()
            : this(new QrzService(), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(5))
        {
        }

        /// <summary>
        /// Create a session with a given service (tests pass a fake).
        /// </summary>
        /// <param name="qrzService">The web requests to use.</param>
        /// <param name="minimumRenewalInterval">Shortest time between automatic logons after a session timeout.</param>
        public QrzSession(IQrzService qrzService, TimeSpan minimumRenewalInterval)
            : this(qrzService, minimumRenewalInterval, TimeSpan.FromSeconds(5))
        {
        }

        /// <summary>
        /// Create a session with a given service (tests pass a fake).
        /// </summary>
        /// <param name="qrzService">The web requests to use.</param>
        /// <param name="minimumRenewalInterval">Shortest time between automatic logons after a session timeout.</param>
        /// <param name="tooManyRequestsDelay">How long to wait before the one retry after "Too many requests".</param>
        public QrzSession(IQrzService qrzService, TimeSpan minimumRenewalInterval, TimeSpan tooManyRequestsDelay)
        {
            this.qrzService = qrzService ?? throw new ArgumentNullException(nameof(qrzService));
            this.minimumRenewalInterval = minimumRenewalInterval;
            this.tooManyRequestsDelay = tooManyRequestsDelay;
        }

        private readonly TimeSpan tooManyRequestsDelay;

        // Lookups wait until this time (DateTime ticks, UTC) after QRZ.com
        // says "Too many requests", so every thread backs off, not just one.
        private long pauseUntilTicks;

        /// <summary>
        /// Raised when QRZ.com answers "Too many requests" and the lookup
        /// will wait and try once more. Raised on the thread doing the lookup;
        /// a UI handler must switch to the UI thread itself. If the retry also
        /// fails, LookUp throws QrzException with Kind TooManyRequests.
        /// </summary>
        public event EventHandler<QrzRetryEventArgs> RetryingAfterTooManyRequests;

        /// <summary>Number of times QRZ.com answered "Too many requests".</summary>
        public int TooManyRequestsCount => tooManyRequestsCount;
        private int tooManyRequestsCount;

        /// <summary>True while a session key is held.</summary>
        public bool IsLoggedOn => sessionKey != null;

        /// <summary>Subscription expiry date from the last reply, or "non-subscriber".</summary>
        public string SubscriptionExpires { get; private set; } = "";

        /// <summary>True when the account has an XML Data subscription.</summary>
        public bool IsSubscriber =>
            !string.IsNullOrEmpty(SubscriptionExpires)
            && SubscriptionExpires.IndexOf("non-subscriber", StringComparison.OrdinalIgnoreCase) < 0;

        /// <summary>The last informational message QRZ.com sent.</summary>
        public string LastMessage { get; private set; } = "";

        /// <summary>
        /// The Count value from the last QRZ.com reply. The spec calls it this
        /// user's lookups in the last 24 hours, but real replies show a much
        /// larger number, so treat it as information only.
        /// </summary>
        public string QrzCount { get; private set; } = "";

        /// <summary>Number of call signs in the cache (found and not found).</summary>
        public int CacheCount => cache.Count;

        /// <summary>Number of requests sent to QRZ.com for call sign lookups.</summary>
        public int RequestCount => requestCount;
        private int requestCount;

        #region Logon

        /// <summary>
        /// Log on to QRZ.com and keep the credentials for automatic logon
        /// when the session expires. The credentials are kept in memory only.
        /// </summary>
        /// <exception cref="QrzException">The logon failed.</exception>
        public void Logon(string userId, string password)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrEmpty(password))
            {
                throw new QrzException(QrzErrorKind.InvalidCredentials, "The QRZ.com user name and password are required.");
            }

            lock (logonLock)
            {
                if (!string.Equals(this.userId, userId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    // Different account: what it found may differ.
                    cache.Clear();
                }

                this.userId = userId.Trim();
                this.password = password;
                sessionKey = null;
                RequestNewSessionKey();
            }
        }

        /// <summary>
        /// Forget the session key and credentials. QRZ.com has no logoff
        /// request; the key simply expires on the server. The cache is kept.
        /// </summary>
        public void Logoff()
        {
            lock (logonLock)
            {
                sessionKey = null;
                userId = "";
                password = "";
            }
        }

        /// <summary>
        /// Must be called while holding logonLock.
        /// </summary>
        private void RequestNewSessionKey()
        {
            lastLogonTime = DateTime.UtcNow;

            string reply = qrzService.RequestSessionKey(userId, password);
            QrzSessionInfo info = QrzXmlParser.ParseSession(QrzXmlParser.Load(reply));
            UpdateSessionStatus(info);

            if (string.IsNullOrEmpty(info.Key))
            {
                sessionKey = null;
                string message = JoinMessages(info);

                if (message.Length == 0)
                {
                    throw new QrzException(QrzErrorKind.Other, "QRZ.com did not return a session key.");
                }

                throw new QrzException(QrzException.Classify(message), message);
            }

            sessionKey = info.Key;
        }

        /// <summary>
        /// Get a new session key after staleKey was rejected. If another
        /// thread already renewed it, use that key instead of logging on again.
        /// </summary>
        private string RenewSessionKey(string staleKey)
        {
            lock (logonLock)
            {
                string current = sessionKey;
                if (current != null && current != staleKey)
                {
                    return current;
                }

                sessionKey = null;

                if (userId.Length == 0 || password.Length == 0)
                {
                    throw new QrzException(QrzErrorKind.NotLoggedOn, "Not logged on to QRZ.com.");
                }

                if (DateTime.UtcNow - lastLogonTime < minimumRenewalInterval)
                {
                    throw new QrzException(QrzErrorKind.TooManyRequests,
                        "The QRZ.com session expired again too soon after logging on.");
                }

                RequestNewSessionKey();
                return sessionKey;
            }
        }

        #endregion

        #region Lookup

        /// <summary>
        /// Look up a call sign on QRZ.com, using the cache when it was
        /// already looked up. Operating suffixes such as /P and /M are
        /// removed first.
        /// </summary>
        /// <param name="callSign">The call sign.</param>
        /// <returns>The record, or null when QRZ.com does not have the call.</returns>
        /// <exception cref="QrzException">Not logged on, the network failed or QRZ.com refused the request.</exception>
        public QrzRecord LookUp(string callSign)
        {
            string call = NormalizeCallSign(callSign);

            if (call.Length == 0)
            {
                return null;
            }

            Lazy<QrzRecord> entry = cache.GetOrAdd(call,
                key => new Lazy<QrzRecord>(() => RequestRecord(key), LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                return entry.Value;
            }
            catch
            {
                // Don't cache failures: the next call should try again.
                ((ICollection<KeyValuePair<string, Lazy<QrzRecord>>>)cache)
                    .Remove(new KeyValuePair<string, Lazy<QrzRecord>>(call, entry));
                throw;
            }
        }

        /// <summary>
        /// Empty the lookup cache.
        /// </summary>
        public void ClearCache()
        {
            cache.Clear();
        }

        /// <summary>
        /// Ask QRZ.com for a call sign, logging on again once if the session expired.
        /// </summary>
        private QrzRecord RequestRecord(string call)
        {
            string key = sessionKey ?? throw new QrzException(QrzErrorKind.NotLoggedOn, "Not logged on to QRZ.com.");

            ParsedReply reply = SendLookup(call, key);

            if (reply.Session.Key.Length == 0
                || QrzException.Classify(reply.Session.Error) == QrzErrorKind.SessionTimeout)
            {
                key = RenewSessionKey(key);
                reply = SendLookup(call, key);

                if (reply.Session.Key.Length == 0)
                {
                    sessionKey = null;
                    string message = JoinMessages(reply.Session);
                    throw new QrzException(
                        message.Length == 0 ? QrzErrorKind.SessionTimeout : QrzException.Classify(message),
                        message.Length == 0 ? "QRZ.com did not accept the session key." : message);
                }
            }

            if (reply.Session.Error.Length > 0)
            {
                QrzErrorKind kind = QrzException.Classify(reply.Session.Error);

                if (kind == QrzErrorKind.NotFound)
                {
                    return null;
                }

                if (kind == QrzErrorKind.Lockout)
                {
                    sessionKey = null;
                }

                throw new QrzException(kind, reply.Session.Error);
            }

            if (reply.Record == null)
            {
                return null;
            }

            reply.Record.Message = reply.Session.Message;
            return reply.Record;
        }

        /// <summary>
        /// Send one lookup. If QRZ.com answers "Too many requests" (in the
        /// reply or as HTTP 429), tell the caller, pause all lookups for
        /// tooManyRequestsDelay and try once more. A second "Too many
        /// requests" is returned (or thrown) to the caller as it is.
        /// </summary>
        private ParsedReply SendLookup(string call, string key)
        {
            for (int attempt = 1; ; attempt++)
            {
                WaitForPause();

                ParsedReply reply;
                try
                {
                    reply = SendLookupOnce(call, key);
                }
                catch (QrzException ex) when (ex.Kind == QrzErrorKind.TooManyRequests)
                {
                    Interlocked.Increment(ref tooManyRequestsCount);
                    if (attempt > 1)
                    {
                        throw;
                    }

                    StartPause(call, ex.Message);
                    continue;
                }

                if (QrzException.Classify(reply.Session.Error) == QrzErrorKind.TooManyRequests)
                {
                    Interlocked.Increment(ref tooManyRequestsCount);
                    if (attempt == 1)
                    {
                        StartPause(call, reply.Session.Error);
                        continue;
                    }
                }

                return reply;
            }
        }

        private void StartPause(string call, string message)
        {
            long until = DateTime.UtcNow.Add(tooManyRequestsDelay).Ticks;
            long current;

            // Keep the later of the two times if another thread set one.
            do
            {
                current = Interlocked.Read(ref pauseUntilTicks);
                if (current >= until)
                {
                    break;
                }
            }
            while (Interlocked.CompareExchange(ref pauseUntilTicks, until, current) != current);

            RetryingAfterTooManyRequests?.Invoke(this, new QrzRetryEventArgs(call, tooManyRequestsDelay, message));
        }

        private void WaitForPause()
        {
            long until = Interlocked.Read(ref pauseUntilTicks);
            long now = DateTime.UtcNow.Ticks;

            if (until > now)
            {
                Thread.Sleep(new TimeSpan(until - now));
            }
        }

        private ParsedReply SendLookupOnce(string call, string key)
        {
            Interlocked.Increment(ref requestCount);

            var document = QrzXmlParser.Load(qrzService.RequestCallSign(call, key));

            if (document == null)
            {
                throw new QrzException(QrzErrorKind.Other, "QRZ.com sent a reply that is not XML.");
            }

            ParsedReply reply = new ParsedReply
            {
                Session = QrzXmlParser.ParseSession(document),
                Record = QrzXmlParser.ParseCallSign(document)
            };

            UpdateSessionStatus(reply.Session);
            return reply;
        }

        private class ParsedReply
        {
            public QrzSessionInfo Session;
            public QrzRecord Record;
        }

        #endregion

        #region Helpers

        private void UpdateSessionStatus(QrzSessionInfo info)
        {
            if (info.SubscriptionExpires.Length > 0)
            {
                SubscriptionExpires = info.SubscriptionExpires;
            }

            if (info.Count.Length > 0)
            {
                QrzCount = info.Count;
            }

            if (info.Message.Length > 0)
            {
                LastMessage = info.Message;
            }
        }

        private static string JoinMessages(QrzSessionInfo info)
        {
            return string.Join("\n", new[] { info.Error, info.Message }.Where(m => !string.IsNullOrWhiteSpace(m)));
        }

        /// <summary>
        /// Upper case, trim, remove stray slashes and operating suffixes
        /// (/P, /M, /MM, /AM, /QRP, /R and the same after a digit such as /4P)
        /// and a call area digit (/6).
        /// </summary>
        public static string NormalizeCallSign(string callSign)
        {
            string call = (callSign ?? "").Trim().ToUpperInvariant().Trim('/');

            while (call.Contains("//"))
            {
                call = call.Replace("//", "/");
            }

            int slash = call.LastIndexOf('/');

            if (slash > 0)
            {
                string suffix = call.Substring(slash + 1);

                if (suffix.Length > 1 && char.IsDigit(suffix[0]) && OperationalSuffixes.Contains(suffix.Substring(1)))
                {
                    suffix = suffix.Substring(1);
                }

                if (OperationalSuffixes.Contains(suffix) || (suffix.Length == 1 && char.IsDigit(suffix[0])))
                {
                    call = call.Substring(0, slash);
                }
            }

            return call;
        }

        #endregion
    }
}
