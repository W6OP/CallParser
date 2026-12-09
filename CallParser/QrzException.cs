/*
 QrzException.cs
 CallParser

 Created by Peter Bourget on 12/9/26.
 Copyright © 2026 Peter Bourget W6OP. All rights reserved.

 Description: Errors returned by QRZ.com lookups.
 */
using System;

namespace W6OP.CallParser
{
    /// <summary>
    /// The kinds of error QRZ.com (or the network) can produce.
    /// </summary>
    public enum QrzErrorKind
    {
        /// <summary>QRZ.com said the session key is no longer valid.</summary>
        SessionTimeout,
        /// <summary>The user name or password was rejected.</summary>
        InvalidCredentials,
        /// <summary>"Connection refused": QRZ.com refuses service to this user.</summary>
        Lockout,
        /// <summary>The call sign is not in the QRZ.com database.</summary>
        NotFound,
        /// <summary>Too many requests, or a new logon was asked for too soon.</summary>
        TooManyRequests,
        /// <summary>QRZ.com could not be reached.</summary>
        NetworkUnavailable,
        /// <summary>No logon has been done, or the logon was cleared.</summary>
        NotLoggedOn,
        /// <summary>Any other message from QRZ.com.</summary>
        Other
    }

    /// <summary>
    /// Details for QrzSession.RetryingAfterTooManyRequests.
    /// </summary>
    public class QrzRetryEventArgs : EventArgs
    {
        public QrzRetryEventArgs(string callSign, TimeSpan delay, string message)
        {
            CallSign = callSign;
            Delay = delay;
            Message = message;
        }

        /// <summary>The call being looked up.</summary>
        public string CallSign { get; }

        /// <summary>How long lookups pause before the retry.</summary>
        public TimeSpan Delay { get; }

        /// <summary>What QRZ.com said.</summary>
        public string Message { get; }
    }

    /// <summary>
    /// Thrown when a QRZ.com logon or lookup fails.
    /// </summary>
    [Serializable]
    public class QrzException : Exception
    {
        public QrzErrorKind Kind { get; }

        public QrzException(QrzErrorKind kind, string message)
            : base(message)
        {
            Kind = kind;
        }

        public QrzException(QrzErrorKind kind, string message, Exception innerException)
            : base(message, innerException)
        {
            Kind = kind;
        }

        /// <summary>
        /// Map a QRZ.com Error or Message text to an error kind.
        /// </summary>
        /// <param name="message">The text QRZ.com returned.</param>
        /// <returns>QrzErrorKind</returns>
        internal static QrzErrorKind Classify(string message)
        {
            string normalized = (message ?? "").Trim().ToLowerInvariant();

            if (normalized.Contains("session timeout") || normalized.Contains("invalid session key"))
            {
                return QrzErrorKind.SessionTimeout;
            }

            if (normalized.Contains("password incorrect"))
            {
                return QrzErrorKind.InvalidCredentials;
            }

            if (normalized.Contains("connection refused"))
            {
                return QrzErrorKind.Lockout;
            }

            if (normalized.Contains("not found"))
            {
                return QrzErrorKind.NotFound;
            }

            if (normalized.Contains("too many request"))
            {
                return QrzErrorKind.TooManyRequests;
            }

            return QrzErrorKind.Other;
        }
    }
}
