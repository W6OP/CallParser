/*
 QrzRecord.cs
 CallParser

 Created by Peter Bourget on 12/9/26.
 Copyright © 2026 Peter Bourget W6OP. All rights reserved.

 Description: The result of a QRZ.com call sign lookup, and the code that
 reads it from the QRZ.com XML reply.
 */
using System;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace W6OP.CallParser
{
    /// <summary>
    /// The fields of a QRZ.com call sign record. Fields QRZ.com did not
    /// send are empty strings.
    /// </summary>
    [Serializable]
    public class QrzRecord
    {
        /// <summary>The call sign QRZ.com returned (may differ from the one asked for).</summary>
        public string CallSign { get; set; } = "";
        /// <summary>Other calls for this record.</summary>
        public string Aliases { get; set; } = "";
        public string FirstName { get; set; } = "";
        public string LastName { get; set; } = "";
        /// <summary>City (QRZ.com addr2).</summary>
        public string City { get; set; } = "";
        /// <summary>US state or Canadian province abbreviation.</summary>
        public string State { get; set; } = "";
        public string County { get; set; } = "";
        public string Country { get; set; } = "";
        /// <summary>DXCC entity number, 0 if not sent.</summary>
        public int Dxcc { get; set; }
        /// <summary>Maidenhead grid square.</summary>
        public string Grid { get; set; } = "";
        public string Latitude { get; set; } = "";
        public string Longitude { get; set; } = "";
        /// <summary>Where QRZ.com got lat/lon: user, geocode, grid, zip, state, dxcc, none.</summary>
        public string GeoLocationSource { get; set; } = "";
        public string CqZone { get; set; } = "";
        public string ItuZone { get; set; } = "";
        public string LotW { get; set; } = "";
        /// <summary>QRZ.com informational message, e.g. that a subscription is needed.</summary>
        public string Message { get; set; } = "";

        /// <summary>
        /// True when QRZ.com sent only part of the record because the
        /// account has no XML Data subscription.
        /// </summary>
        public bool IsSubscriptionLimited =>
            Message.IndexOf("subscription", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// The Session part of a QRZ.com reply.
    /// </summary>
    internal class QrzSessionInfo
    {
        public string Key { get; set; } = "";
        public string Error { get; set; } = "";
        public string Message { get; set; } = "";
        public string Count { get; set; } = "";
        /// <summary>Subscription expiry date, or "non-subscriber".</summary>
        public string SubscriptionExpires { get; set; } = "";
    }

    /// <summary>
    /// Reads QRZ.com XML replies.
    /// </summary>
    internal static class QrzXmlParser
    {
        private static readonly XNamespace QrzNamespace = "http://xmldata.qrz.com";

        /// <summary>
        /// Parse the reply text. Returns null if it is not XML.
        /// </summary>
        internal static XDocument Load(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml))
            {
                return null;
            }

            try
            {
                return XDocument.Parse(xml);
            }
            catch (XmlException)
            {
                return null;
            }
        }

        internal static QrzSessionInfo ParseSession(XDocument document)
        {
            QrzSessionInfo info = new QrzSessionInfo();
            XElement session = FindElement(document?.Root, "Session");

            if (session == null)
            {
                return info;
            }

            info.Key = Value(session, "Key");
            info.Error = Value(session, "Error");
            info.Message = Value(session, "Message");
            info.Count = Value(session, "Count");
            info.SubscriptionExpires = Value(session, "SubExp");

            return info;
        }

        /// <summary>
        /// Read the Callsign part of a reply. Returns null if there is none.
        /// </summary>
        internal static QrzRecord ParseCallSign(XDocument document)
        {
            XElement callSign = FindElement(document?.Root, "Callsign");

            if (callSign == null)
            {
                return null;
            }

            int.TryParse(Value(callSign, "dxcc"), out int dxcc);

            return new QrzRecord
            {
                CallSign = Value(callSign, "call"),
                Aliases = Value(callSign, "aliases"),
                FirstName = Value(callSign, "fname"),
                LastName = Value(callSign, "name"),
                City = Value(callSign, "addr2"),
                State = Value(callSign, "state"),
                County = Value(callSign, "county"),
                Country = Value(callSign, "country"),
                Dxcc = dxcc,
                Grid = Value(callSign, "grid"),
                Latitude = Value(callSign, "lat"),
                Longitude = Value(callSign, "lon"),
                GeoLocationSource = Value(callSign, "geoloc"),
                CqZone = Value(callSign, "cqzone"),
                ItuZone = Value(callSign, "ituzone"),
                LotW = Value(callSign, "lotw")
            };
        }

        /// <summary>
        /// Find a child element by local name, with or without the QRZ namespace.
        /// </summary>
        private static XElement FindElement(XElement parent, string name)
        {
            if (parent == null)
            {
                return null;
            }

            return parent.Element(QrzNamespace + name)
                ?? parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);
        }

        private static string Value(XElement parent, string name)
        {
            return FindElement(parent, name)?.Value.Trim() ?? "";
        }
    }
}
