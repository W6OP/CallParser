using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Xml.Serialization;

namespace W6OP.CallParser
{
    [Serializable]
    public class PrefixData
    {
        const string PortableIndicator = "/";
        const string StopIndicator = ".";

        /// <summary>
        /// Normal constructor.
        /// </summary>
        /// <param name="element"></param>
        internal PrefixData(XElement element)
        {
            PrefixXml = element;
            InitializeCallSignInfo();
            CallSignFlags = new HashSet<CallSignFlags>();
        }

        /// <summary>
        /// Constructor used for QRZ.com
        /// </summary>
        /// <param name="xDocument"></param>
        internal PrefixData(XDocument xDocument)
        {
            IsQRZInformation = true;
            InitializeCallSignInfo(xDocument);
            CallSignFlags = new HashSet<CallSignFlags>();
        }

        /// <summary>
        /// sort so we look at the longest first - otherwise could exit on shorter match.
        /// Sorted once here, after all masks are added, not again on every lookup.
        /// </summary>
        internal void SortMaskList()
        {
           SortedMaskList = MaskList.OrderByDescending(x => x.Count).ToList();
           SortedMaskBits = SortedMaskList.Select(BuildMaskBits).ToList();
        }

        // public properties

        // // sort so we look at the longest first - otherwise could exit on shorter match
        private List<List<string[]>> SortedMaskList = null;
        // the characters each mask allows, as bits - see BuildMaskBits
        private List<ulong[]> SortedMaskBits = null;
        private HashSet<List<string[]>> MaskList = new HashSet<List<string[]>>();

        /// <summary>
        /// Dictionaries with up to the first four characters of a call.
        /// Much faster search.
        /// </summary>
        internal Dictionary<string, byte> PrimaryIndexKey = new Dictionary<string, byte>();
        internal Dictionary<string, byte> SecondaryIndexKey = new Dictionary<string, byte>();
        internal Dictionary<string, byte> TertiaryIndexKey = new Dictionary<string, byte>();
        internal Dictionary<string, byte> QuatinaryIndexKey = new Dictionary<string, byte>();

        /// <summary>
        /// True when a mask is too short to test the third (or fourth) character,
        /// so any character there can still match. SetSearchRank accepts such
        /// a mask at a longer pattern, so the index check must not drop it.
        /// </summary>
        internal bool HasMaskShorterThanThree;
        internal bool HasMaskShorterThanFour;

        /// <summary>
        /// Could a mask of this entry match this third character?
        /// </summary>
        internal bool MayMatchThird(string third) =>
            HasMaskShorterThanThree || TertiaryIndexKey.ContainsKey(third);

        /// <summary>
        /// Could a mask of this entry match this fourth character?
        /// </summary>
        internal bool MayMatchFourth(string fourth) =>
            HasMaskShorterThanFour || QuatinaryIndexKey.ContainsKey(fourth);

        public bool IsQRZInformation { get; set; }

        internal XElement PrefixXml { get; set; }

        private HashSet<int> dxccMerged;
        public HashSet<int> DXCCMerged { get => dxccMerged; set => dxccMerged = value; }

        public int WAE { get; set; }
        public string Iota { get; set; }
        public string WAP { get; set; }
        public HashSet<int> CQ { get; set; }
        public HashSet<int> ITU { get; set; }
        public string Admin1 { get; set; }
        public string Latitude { get; set; }
        public string Longitude { get; set; }

        //from callbook -----------------------------
        public string Continent { get; set; }
        public string TimeZone { get; set; }
        public string Admin2 { get; set; }
        public string Name { get; set; }
        public string QTH { get; set; }
        public string Comment { get; set; }
        public long CallbookEntry { get; set; }
        // ----------------------------------------
        public PrefixKind Kind { get; set; }
        public string Country { get; set; }
        public string Province { get; set; }
        public string StartDate { get; set; }
        public string EndDate { get; set; }
        public bool IsIota { get; set; }
        // Call sign as entered
        public string CallSign { get; set; }
        // call sign without the prefix/suffix
        public string BaseCall { get; set; }
        public string FullPrefix { get; set; }
        public string MainPrefix { get; set; }
        public HashSet<CallSignFlags> CallSignFlags { get; set; }

        #region QRZ Fields

        public string FirstName { get; set; }
        public string LastName { get; set; }
        public string County { get; set; }
        public string Grid { get; set; }
        public bool LotW { get; set; }
        public int DXCC;
        public void SetDXCC(int value)
        {
            DXCC = value;
            DXCCMerged = new HashSet<int>(value);
        }

        #endregion

        /// <summary>
        /// If a stop character "." is found we stop collecting masks.
        /// </summary>
        /// <param name="first"></param>
        /// <param name="second"></param>
        /// <param name="stopCharacterFound"></param>
        /// <returns></returns>
        internal List<List<string[]>> GetMaskList(string first, string second, bool stopCharacterFound)
        {
            var componentList = new List<List<string[]>>();

            foreach (var maskItem in SortedMaskList)
            {
                if (stopCharacterFound)
                {
                    if (Array.IndexOf(maskItem[0], first) != -1 && Array.IndexOf(maskItem[1], second) != -1 && Array.IndexOf(maskItem[maskItem.Count - 1], StopIndicator) != -1)
                    {
                        componentList.Add(maskItem);
                    }
                }
                else
                {
                    if (maskItem[maskItem.Count - 1].Length == 1)
                    {
                        // if there is only one stop indicator (".") we quit here
                        if (Array.IndexOf(maskItem[0], first) != -1 && Array.IndexOf(maskItem[1], second) != -1 && Array.IndexOf(maskItem[maskItem.Count - 1], StopIndicator) == -1)
                        {
                            componentList.Add(maskItem);
                        }
                    } 
                    else
                    {
                        if (Array.IndexOf(maskItem[0], first) != -1 && Array.IndexOf(maskItem[1], second) != -1)
                        {
                            componentList.Add(maskItem);
                        }
                    }

                }
            }

            return componentList;
        }

        /// <summary>
        /// Determine if a mask exists that matches the prefix.
        /// The search rank determines the order of display
        /// and sometimes if others get to be displayed.
        /// // VK0M/MB5KET hits Heard I. first and then Macquarie but Macquarie
        /// is correct - VP2V/, VP2M/ also
        /// The rank is returned, not stored on this object, because the same
        /// PrefixData is shared by lookups running in parallel.
        /// </summary>
        /// <param name="prefix"></param>
        /// <param name="excludePortablePrefixes"></param>
        /// <returns>The search rank, or 0 when no mask matches.</returns>
        internal int GetSearchRank(string prefix, bool excludePortablePrefixes)
        {
            int prefixLength = prefix.Length;

            // the first two characters are always compared (a shorter prefix throws, as before)
            if (prefixLength < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(prefix));
            }

            for (int index = 0; index < SortedMaskList.Count; index++)
            {
                List<string[]> maskItem = SortedMaskList[index];
                ulong[] maskBits = SortedMaskBits[index];

                // get the smaller of the two
                int maxLength = prefixLength < maskItem.Count ? prefixLength : maskItem.Count;

                // short circuit if first character fails
                if (!MaskAllows(maskItem, maskBits, 0, prefix[0]))
                {
                    continue;
                }

                // if exclude portable prefixes and the last character is a "/"
                if (excludePortablePrefixes && (maskItem[maskItem.Count - 1][0] == PortableIndicator))
                {
                    continue;
                }

                // only masks of two to seven characters are compared
                if (maxLength < 2 || maxLength > 7)
                {
                    continue;
                }

                // every character up to the shorter of the prefix and the mask must match
                var position = 1;
                while (position < maxLength && MaskAllows(maskItem, maskBits, position, prefix[position]))
                {
                    position++;
                }

                if (position == maxLength)
                {
                    return maxLength;
                }
            }

            return 0;
        }

        /// <summary>
        /// Does this position of the mask hold this character? The same answer
        /// as Array.IndexOf(maskItem[position], character as a string) != -1,
        /// but plain ASCII characters are looked up in a bit set.
        /// </summary>
        private static bool MaskAllows(List<string[]> maskItem, ulong[] maskBits, int position, char character)
        {
            if (character < 64)
            {
                return (maskBits[position * 2] & (1UL << character)) != 0;
            }

            if (character < 128)
            {
                return (maskBits[position * 2 + 1] & (1UL << (character - 64))) != 0;
            }

            return Array.IndexOf(maskItem[position], character.ToString()) != -1;
        }

        /// <summary>
        /// For each mask in SortedMaskList, two ulongs per position: bit n is
        /// set when that position holds the one-character string for ASCII n.
        /// </summary>
        private static ulong[] BuildMaskBits(List<string[]> maskItem)
        {
            var bits = new ulong[maskItem.Count * 2];

            for (int position = 0; position < maskItem.Count; position++)
            {
                foreach (string value in maskItem[position])
                {
                    if (value != null && value.Length == 1 && value[0] < 128)
                    {
                        char character = value[0];
                        if (character < 64)
                        {
                            bits[position * 2] |= 1UL << character;
                        }
                        else
                        {
                            bits[position * 2 + 1] |= 1UL << (character - 64);
                        }
                    }
                }
            }

            return bits;
        }

        /// <summary>
        /// The index key is a character that can be the first letter of a call.
        /// This way I can search faster.
        /// </summary>
        /// <param name="value"></param>
        internal void SetPrimaryMaskList(List<string[]> value)
        {
            MaskList.Add(value);

            if (value.Count < 3)
            {
                HasMaskShorterThanThree = true;
            }

            if (value.Count < 4)
            {
                HasMaskShorterThanFour = true;
            }

            foreach (var first in value[0])
            {
                if (!PrimaryIndexKey.ContainsKey(first))
                {
                    PrimaryIndexKey.Add(first, new byte() { });
                }
            }

            if (value.Count > 1)
            {
                SetSecondaryMaskList(value);
            }
        }

        /// <summary>
        /// The index key is a character that can be the second letter of a call.
        /// This way I can search faster.
        /// </summary>
        /// <param name="value"></param>
        internal void SetSecondaryMaskList(List<string[]> value)
        {
            foreach (var second in value[1])
            {
                if (!SecondaryIndexKey.ContainsKey(second))
                {
                    SecondaryIndexKey.Add(second, new byte() { });
                }
            }

            if (value.Count > 2)
            {
                SetTertiaryMaskList(value);
            }
        }

        /// <summary>
        /// The index key is a character that can be the third letter of a call.
        /// This way I can search faster.
        /// </summary>
        /// <param name="value"></param>
        internal void SetTertiaryMaskList(List<string[]> value)
        {
            foreach (var third in value[2])
            {
                if (!TertiaryIndexKey.ContainsKey(third))
                {
                    TertiaryIndexKey.Add(third, new byte() { });
                }
            }

            if (value.Count > 3)
            {
                SetQuatinaryMaskList(value);
            }
        }

        /// <summary>
        /// The index key is a character that can be the fourth letter of a call.
        /// This way I can search faster. 
        /// </summary>
        /// <param name="value"></param>
        internal void SetQuatinaryMaskList(List<string[]> value)
        {
            foreach (var fourth in value[3])
            {
                if (!QuatinaryIndexKey.ContainsKey(fourth))
                {
                    QuatinaryIndexKey.Add(fourth, new byte() { });
                }
            }
        }

        /// <summary>
        /// 
        /// </summary>
        private void InitializeCallSignInfo()
        {
            string currentValue;

            foreach (XElement element in PrefixXml.Elements())
            {
                currentValue = element.Value;

                switch (element.Name.ToString())
                {
                    case "masks":
                        break;
                    case "label":
                        FullPrefix = currentValue ?? "";
                        if (FullPrefix.Contains(StopIndicator))
                        {
                            // get string after the "."
                            MainPrefix = FullPrefix.Substring(FullPrefix.LastIndexOf('.') + 1);
                        }
                        else
                        {
                            MainPrefix = FullPrefix;
                        }
                        break;
                    case "kind":
                        Kind = EnumEx.GetValueFromDescription<PrefixKind>(currentValue);
                        //initialize since DXCC.Kind does not have province field
                        //-prevent user having to check for null on a common field
                        if (Kind == PrefixKind.DXCC)
                        {
                            Province = "";
                        }
                        break;
                    case "country":
                        Country = currentValue ?? "";
                        break;
                    case "province":
                        Province = currentValue ?? "";
                        break;
                    case "dxcc_entity":
                        SetDXCC(Convert.ToInt32(currentValue));
                        break;
                    case "cq_zone":
                        CQ = BuildZoneList(currentValue);
                        break;
                    case "itu_zone":
                        ITU = BuildZoneList(currentValue);
                        break;
                    case "continent":
                        Continent = currentValue ?? "";
                        break;
                    case "time_zone":
                        TimeZone = currentValue ?? "";
                        break;
                    case "lat":
                        Latitude = currentValue ?? "";
                        break;
                    case "long":
                        Longitude = currentValue ?? "";
                        break;
                    case "city":
                        QTH = currentValue ?? "";
                        break;
                    case "wap_entity":
                        WAP = currentValue ?? "";
                        break;
                    case "wae_entity":
                        WAE = Convert.ToInt32(currentValue);
                        break;
                    case "province_id":
                        Admin1 = currentValue ?? "";
                        break;
                    case "start_date":
                        StartDate = currentValue ?? "";
                        break;
                    case "end_date":
                        EndDate = currentValue ?? "";
                        break;
                    default:
                        currentValue = null;
                        break;
                }
            }
        }

        /// <summary>
        /// Parse the QRZ.com response
        /// </summary>
        /// <param name="xDocument"></param>
        private void InitializeCallSignInfo(XDocument xDocument)
        {
            XNamespace xName = "http://xmldata.qrz.com";

            var error = xDocument.Descendants(xName + "Session").Select(x => x.Element(xName + "Error")).FirstOrDefault();

            if (error == null)
            {
                var key = xDocument.Descendants(xName + "Session").Select(x => x.Element(xName + "Key").Value).FirstOrDefault();

                if (key != null)
                {
                    CallSign = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "call")).FirstOrDefault() ?? "";
                    FirstName = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "fname")).FirstOrDefault() ?? "";
                    LastName = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "name")).FirstOrDefault() ?? "";
                    DXCC = (int?)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "dxcc")).FirstOrDefault() ?? 0;
                    Latitude = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "lat")).FirstOrDefault() ?? "";
                    Longitude = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "lon")).FirstOrDefault() ?? "";
                    Grid = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "grid")).FirstOrDefault() ?? "";
                    Country = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "country")).FirstOrDefault() ?? "";
                    Province = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "state")).FirstOrDefault() ?? "";
                    County = (string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "county")).FirstOrDefault() ?? "";
                    CQ = BuildZoneList((string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "cqzone")).FirstOrDefault()) ?? new HashSet<int>();
                    ITU = BuildZoneList((string)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "ituzone")).FirstOrDefault()) ?? new HashSet<int>();
                    LotW = (bool?)xDocument.Descendants(xName + "Callsign").Select(x => x.Element(xName + "lotw")).FirstOrDefault() ?? false;
                    Kind = PrefixKind.DXCC;
                }
            }
        }


        /// <summary>
        /// Build a list of CQ or ITU Zones.
        /// </summary>
        /// <param name="currentValue"></param>
        /// <returns></returns>
        private HashSet<int> BuildZoneList(string currentValue)
        {
            var zones = new List<int>();

            if (!string.IsNullOrEmpty(currentValue))
            {
                zones = currentValue.Split(',').Select(int.Parse).ToList();
            }

            return zones.ToHashSet();
        }

        // CLONING code - save for some future use

        internal PrefixData ShallowCopy()
        {
            return (PrefixData)this.MemberwiseClone();
        }

        /// <summary>
        /// Deep clone of this object.
        /// The first time through it will throw a file not found exception.
        /// This is a known problem Microsoft won't fix. The XmlSerializer
        /// constructor handles this error.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="object2Copy"></param>
        /// <param name="objectCopy"></param>
        public void DeepCopy<T>(ref T object2Copy, ref T objectCopy)
        {
            using var stream = new MemoryStream();
            var serializer = new XmlSerializer(typeof(T));

            serializer.Serialize(stream, object2Copy);
            stream.Position = 0;
            objectCopy = (T)serializer.Deserialize(stream);
        }


    } // end class
}

/*
 <QRZDatabase version="1.33" xmlns="http://xmldata.qrz.com">
  <Callsign>
    <call>W6OP</call>
    <aliases>WA6YUL</aliases>
    <dxcc>291</dxcc>
    <fname>Peter H</fname>
    <name>Bourget</name>
    <addr1>3422 Five Mile Dr</addr1>
    <addr2>Stockton</addr2>
    <state>CA</state>
    <zip>95219</zip>
    <country>United States</country>
    <lat>38.010872</lat>
    <lon>-121.355854</lon>
    <grid>CM98ha</grid>
    <county>San Joaquin</county>
    <ccode>271</ccode>
    <fips>06077</fips>
    <land>United States</land>
    <efdate>2015-03-14</efdate>
    <expdate>2025-05-20</expdate>
    <class>E</class>
    <codes>HVIE</codes>
    <qslmgr>DIRECT: SAE OR LOTW OR BUREAU</qslmgr>
    <email>pbourget@w6op.com</email>
    <u_views>8627</u_views>
    <bio>1800</bio>
    <biodate>2015-07-16 00:32:36</biodate>
    <image>https://s3.amazonaws.com/files.qrz.com/p/w6op/w6op.jpg</image>
    <imageinfo>300:400:48591</imageinfo>
    <moddate>2019-04-17 18:15:56</moddate>
    <MSA>8120</MSA>
    <AreaCode>209</AreaCode>
    <TimeZone>Pacific</TimeZone>
    <GMTOffset>-8</GMTOffset>
    <DST>Y</DST>
    <eqsl>0</eqsl>
    <mqsl>1</mqsl>
    <cqzone>3</cqzone>
    <ituzone>6</ituzone>
    <lotw>1</lotw>
    <user>W6OP</user>
    <geoloc>user</geoloc>
  </Callsign>
  <Session>
    <Key>fb2e6a25bbcbd20474b0a5415b7995b8</Key>
    <Count>9486140</Count>
    <SubExp>Tue Dec 29 00:00:00 2020</SubExp>
    <GMTime>Tue May  5 19:02:47 2020</GMTime>
    <Remark>cpu: 0.043s</Remark>
  </Session>
</QRZDatabase> 
 */

