/*
 QrzService.cs
 CallParser

 Created by Peter Bourget on 12/9/26.
 Copyright © 2026 Peter Bourget W6OP. All rights reserved.

 Description: The raw web requests to the QRZ.com XML service.
 Holds no state: the session key and credentials are passed in by QrzSession.
 */
using System;
using System.IO;
using System.Net;
using System.Text;

namespace W6OP.CallParser
{
    /// <summary>
    /// The two QRZ.com requests a QrzSession needs. Tests replace this
    /// with a fake that returns prepared XML.
    /// </summary>
    public interface IQrzService
    {
        /// <summary>
        /// Log on to QRZ.com.
        /// </summary>
        /// <returns>The raw XML reply.</returns>
        string RequestSessionKey(string userId, string password);

        /// <summary>
        /// Look up a call sign.
        /// </summary>
        /// <returns>The raw XML reply.</returns>
        string RequestCallSign(string callSign, string sessionKey);
    }

    /// <summary>
    /// Sends requests to https://xmldata.qrz.com/xml/current/.
    /// Throws QrzException(NetworkUnavailable) when QRZ.com can't be reached.
    /// </summary>
    public class QrzService : IQrzService
    {
        private const string BaseUrl = "https://xmldata.qrz.com/xml/current/";

        /// <summary>
        /// Sent to QRZ.com to identify the program.
        /// </summary>
        public string Agent { get; set; } = "W6OP.CallParser-2.1";

        /// <summary>
        /// Request timeout in milliseconds.
        /// </summary>
        public int TimeoutMilliseconds { get; set; } = 20000;

        static QrzService()
        {
            // .NET Framework may default to old TLS versions; QRZ.com needs TLS 1.2.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }

        public string RequestSessionKey(string userId, string password)
        {
            string url = BaseUrl
                + "?username=" + Uri.EscapeDataString(userId ?? "")
                + "&password=" + Uri.EscapeDataString(password ?? "")
                + "&agent=" + Uri.EscapeDataString(Agent);

            return Get(url);
        }

        public string RequestCallSign(string callSign, string sessionKey)
        {
            string url = BaseUrl
                + "?s=" + Uri.EscapeDataString(sessionKey ?? "")
                + "&callsign=" + Uri.EscapeDataString(callSign ?? "");

            return Get(url);
        }

        private string Get(string url)
        {
            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
                request.Timeout = TimeoutMilliseconds;
                request.ReadWriteTimeout = TimeoutMilliseconds;
                request.UserAgent = Agent;

                using HttpWebResponse response = (HttpWebResponse)request.GetResponse();
                using StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (WebException ex) when ((ex.Response as HttpWebResponse)?.StatusCode == (HttpStatusCode)429)
            {
                throw new QrzException(QrzErrorKind.TooManyRequests, "QRZ.com: too many requests (HTTP 429).", ex);
            }
            catch (WebException ex)
            {
                // Don't include the URL: it holds the password or session key.
                throw new QrzException(QrzErrorKind.NetworkUnavailable,
                    "Could not reach QRZ.com: " + ex.Message, ex);
            }
        }
    }
}
