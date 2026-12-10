
/*
 CallLookUp.cs
 CallParser
 
 Created by Peter Bourget on 3/11/19.
 Copyright © 2019 Peter Bourget W6OP. All rights reserved.
 
 Description: Analyze a call sign and find its meta data using the call sign prefix.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace W6OP.CallParser
{
    public class CallLookUp
    {
        // used in ReplaceCallArea()
        private readonly char[] OneCharPrefs = new char[] { 'I', 'K', 'N', 'W', 'R', 'U' };
        private readonly char[] XNUM_SET = new char[] { '0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '#', '[' };

        /// <summary>
        /// True indicates multiple hits are merged into one.
        /// </summary>
        private bool mergeHits;
        public bool MergeHits { get => mergeHits; set => mergeHits = value; }

        /// <summary>
        /// Everything one lookup writes while it runs. Each call sign gets its
        /// own, so lookups running in parallel never share or overwrite it.
        /// </summary>
        private sealed class LookupState
        {
            internal readonly List<Hit> Hits = new List<Hit>();

            /// <summary>
            /// The batch cache, or null for a single lookup.
            /// </summary>
            internal readonly ConcurrentDictionary<string, List<Hit>> Cache;

            internal LookupState(ConcurrentDictionary<string, List<Hit>> cache)
            {
                Cache = cache;
            }
        }

        /// <summary>
        /// Dictionary of all possible patterns - speeds lookup
        /// </summary>
        private readonly ConcurrentDictionary<string, List<PrefixData>> CallSignPatterns;
        private readonly ConcurrentDictionary<string, List<PrefixData>> PortablePrefixes;

        /// <summary>
        /// Pattern and first two characters to the prefixDatas that can match them.
        /// </summary>
        private readonly ConcurrentDictionary<(string pattern, string first, string second), PrefixData[]> PatternCandidates =
            new ConcurrentDictionary<(string pattern, string first, string second), PrefixData[]>();

        private SortedDictionary<int, PrefixData> adifs;

        private void SetAdifs(SortedDictionary<int, PrefixData> value)
        {
            adifs = value;
        }

        private readonly string StopIndicator = ".";

        /// <summary>
        /// The QRZ.com session used by QrzLogon and LookUpQrz. It holds
        /// the session key and caches lookups for the life of this object.
        /// </summary>
        public QrzSession Qrz { get; }

        /// <summary>
        /// Public constructor.
        /// </summary>
        /// <param name="prefixFileParser"></param>
        public CallLookUp(PrefixFileParser prefixFileParser)
            : this(prefixFileParser, new QrzSession())
        {
        }

        /// <summary>
        /// Constructor with a given QRZ.com session (for tests, or to share one session).
        /// </summary>
        /// <param name="prefixFileParser"></param>
        /// <param name="qrzSession"></param>
        public CallLookUp(PrefixFileParser prefixFileParser, QrzSession qrzSession)
        {
            CallSignPatterns = prefixFileParser.CallSignPatterns;
            SetAdifs(prefixFileParser.Adifs);
            PortablePrefixes = prefixFileParser.PortablePrefixes;

            Qrz = qrzSession ?? throw new ArgumentNullException(nameof(qrzSession));
        }

        #region QRZ.com

        /// <summary>
        /// Log on to QRZ.com. The credentials are kept in memory only, so the
        /// session can log on again by itself when the key expires.
        /// </summary>
        /// <exception cref="QrzException">The logon failed.</exception>
        public void QrzLogon(string userId, string password)
        {
            Qrz.Logon(userId, password);
        }

        /// <summary>
        /// Forget the QRZ.com session key and credentials.
        /// </summary>
        public void QrzLogoff()
        {
            Qrz.Logoff();
        }

        /// <summary>
        /// Look up a call sign on QRZ.com for its grid, state and other
        /// details. Each call is asked only once; later lookups come from
        /// the cache. Safe to call from several threads.
        /// </summary>
        /// <param name="callSign">The call sign.</param>
        /// <returns>The QRZ.com record, or null when QRZ.com does not have the call.</returns>
        /// <exception cref="QrzException">Not logged on, the network failed or QRZ.com refused the request.</exception>
        public QrzRecord LookUpQrz(string callSign)
        {
            return Qrz.LookUp(callSign);
        }

        #endregion

        /// <summary>
        /// Look up a single call sign. First make sure it is a valid call sign.
        /// </summary>
        /// <param name="callSign"></param>
        /// <returns>IEnumerable<Hit></returns>
        public IEnumerable<Hit> LookUpCall(string callSign)
        {
            var state = new LookupState(null);

            try
            {
                ProcessCallSign(callSign.ToUpper(), state);
            }
            catch (Exception)
            {
                throw new Exception("Invalid call sign format.");
            }

            return InReturnOrder(state.Hits);
        }

        /// <summary>
        /// Hits are returned last built first, the order the earlier
        /// ConcurrentBag gave, so callers see the same order as before.
        /// </summary>
        private static List<Hit> InReturnOrder(List<Hit> hits)
        {
            var ordered = new List<Hit>(hits.Count);
            for (int i = hits.Count - 1; i >= 0; i--)
            {
                ordered.Add(hits[i]);
            }
            return ordered;
        }

        /// <summary>
        /// Batch lookup of call signs. A List<string> of calls may be sent in
        /// and each processed in parallel. A limit of 1 million per batch is
        /// enforced as Windows cannot handle the memory requirements for larger
        /// collections (32 bit).
        /// 
        /// Why return IEnumerable<Hit>.
        /// Does code that calls the method only expect to iterate over it? Return an IEnumerable.
        /// You shouldn't care about what the caller does with it, because the return type 
        /// clearly states what the returned value is capable of doing. Any caller that gets 
        /// an IEnumerable result knows that if they want indexed access of the result, 
        /// they will have to convert to a List, because IEnumerable simple isn't capable 
        /// of it until it's been enumerated and put into an indexed structure. 
        /// Don't assume what the callers are doing, otherwise you end up taking functionality 
        /// away from them. For example, by returning a List, you've taken away the ability to 
        /// stream results which can have its own performance benefits. Your implementation 
        /// may change, but the caller can always turn an IEnumerable into a List if they need to.
        ///
        /// For large batches, turn on server garbage collection in the calling program's
        /// App.config: &lt;runtime&gt;&lt;gcServer enabled="true"/&gt;&lt;/runtime&gt;. It roughly
        /// doubles the speed on a 4-core machine. See README.md.
        /// </summary>
        /// <param name="callSigns"></param>
        /// <returns>IEnumerable<Hit></returns>
        public IEnumerable<Hit> LookUpCall(List<string> callSigns)
        {
            if (callSigns == null)
            {
                throw new Exception("The call sign list must contain at least one entry.");
            }

            // all the hits of each call sign, so a repeated call is not processed again
            var cache = new ConcurrentDictionary<string, List<Hit>>();
            // the hits of each call sign by its position, so the results come
            // back in the order of the list whatever order the threads finish in
            var results = new List<Hit>[callSigns.Count];

            // comment out for debugging - need to use a plain for loop for debugging
            _ = Parallel.For(0, callSigns.Count, index =>
            {
                var state = new LookupState(cache);

                try
                {
                    ProcessCallSign(callSigns[index].ToUpper(), state);
                }
                catch (Exception)
                {
                    // invalid call sign - bury exception
                }

                results[index] = state.Hits;
            });

            var hitList = new List<Hit>();
            foreach (var hits in results)
            {
                hitList.AddRange(InReturnOrder(hits));
            }

            return hitList;
        }

        /// <summary>
        /// Process a call sign into its component parts ie: W6OP/W4
        /// Call signs in the international series are formed as indicated in Nos. 19.51 to 19.71. 
        /// The first two characters shall be two letters or a letter followed by a digit or a digit followed by a letter.
        /// The first two characters or in certain cases the first character of a call sign constitute the nationality identification.
        /// 
        /// For call sign series beginning with B, F, G, I, K, M, N, R, W and 2, only the first character is required for nationality identification. 
        /// In the cases of half series (i.e. when the first two characters are allocated to more than one Member State), 
        /// the first three characters are required for nationality identification.
        /// </summary>
        /// <param name="callSign"></param>
        private static bool HasWhiteSpace(string callSign)
        {
            foreach (char c in callSign)
            {
                if (char.IsWhiteSpace(c))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Does the call contain this many "/" in a row?
        /// </summary>
        private static bool HasSlashRun(string callSign, int length)
        {
            int run = 0;
            foreach (char c in callSign)
            {
                run = c == '/' ? run + 1 : 0;
                if (run == length)
                {
                    return true;
                }
            }
            return false;
        }

        private void ProcessCallSign(string callSign, LookupState state)
        {
            // only trim call sign if neccessary to reduce string allocations
            if (HasWhiteSpace(callSign))
            {
                callSign = callSign.Trim();
                // if there is a space in the call, reject it immediatley
                if (HasWhiteSpace(callSign))
                {
                    return;
                }
            }

            // strip leading or trailing "/"  /W6OP/
            // (an empty call throws here and is reported as invalid)
            if (callSign[0] == '/')
            {
                callSign = callSign.Substring(1);
            }

            if (callSign[callSign.Length - 1] == '/')
            {
                callSign = callSign.Remove(callSign.Length - 1, 1);
            }

            // plain loops - String.IndexOf(string) is slow on .NET Framework
            if (HasSlashRun(callSign, 2))
            {
                callSign = callSign.Replace("//", "/");
            }

            if (HasSlashRun(callSign, 3))
            {
                callSign = callSign.Replace("///", "/");
            }

            // look in the cache first
            if (state.Cache != null && state.Cache.TryGetValue(callSign, out var cachedHits))
            {
                state.Hits.AddRange(cachedHits);
                return;
            }

            CallStructure callStructure = new CallStructure(callSign, PortablePrefixes);

            if (callStructure.CallStructureType != CallStructureType.Invalid)
            {
                CollectMatches(callStructure, state);
            }

            // cache all the hits of this call (none for a call that does not
            // resolve) - the list is not changed after this
            state.Cache?.TryAdd(callSign, state.Hits);
        }

        /// <summary>
        /// First see if we can find a match for the full prefix. I don't use the base call in the tuple
        /// but pass it in for future use. If there is not a match start removing characters from the 
        /// back until we can find a match.
        /// Once we have a match we will see if we can find a child that is a better match. Also get the
        /// DXCC parent if this is not a top level entity.
        /// Need to clone (shallow copy) each object so the full callsign is assigned correctly to each hit.
        /// </summary>
        /// <param name="callOrPrefix"></param>
        /// /// <param name="fullCall"></param>

        private void CollectMatches(CallStructure callStructure, LookupState state)
        {
            var callStructureType = callStructure.CallStructureType;

            // ValidStructures = ':C:C#:C#M:C#T:CM:CM#:CMM:CMP:CMT:CP:CPM:CT:PC:PCM:PCT:';
            switch (callStructureType) // GT3UCQ/P
            {
                case CallStructureType.CallPrefix:
                case CallStructureType.PrefixCall:
                case CallStructureType.CallPortablePrefix:
                case CallStructureType.CallPrefixPortable:
                case CallStructureType.PrefixCallPortable:
                case CallStructureType.PrefixCallText:
                    if (CheckForPortablePrefix(callStructure, state)) { return; }
                    break;
                case CallStructureType.CallDigit:
                    if (CheckReplaceCallArea(callStructure, state)) { return; }
                    break;
                default:
                    break;
            }

            _ = SearchMainDictionary(callStructure, true, state);
        }

        /// <summary>
        /// Search the CallSignDictionary for a hit with the full call. If it doesn't 
        /// hit remove characters from the end until hit or there are no letters left.  
        /// string[] validCallStructures = { "@#@@", "@#@@@", "@##@", "@##@@", "@##@@@", "@@#@", "@@#@@", "@@#@@@", "#@#@", "#@#@@", "#@#@@@", "#@@#@", "#@@#@@" };
        /// </summary>
        /// <param name="searchTerm"></param>
        /// <param name="baseCall"></param>
        /// <param name="fullCall"></param>
        /// <param name="saveHit"></param>
        /// <param name="mainPrefix"></param>
        /// <returns></returns>
        private string SearchMainDictionary(CallStructure callStructure, bool saveHit, LookupState state)
        {
            var baseCall = callStructure.BaseCall;
            var prefix = callStructure.Prefix;
            var matches = new HashSet<PrefixData>();
            StringBuilder pattern;
            string mainPrefix;

            var firstFourCharacters = (firstLetter: "", secondLetter: "", thirdLetter: "", fourthLetter: "");

            // this could be simplified but is almost 1 sec faster this way per million calls
            switch (callStructure.CallStructureType)
            {
                case CallStructureType.PrefixCall:
                    firstFourCharacters = DetermineMaskComponents(prefix);
                    pattern = callStructure.BuildPattern(callStructure.Prefix);
                    baseCall = prefix;
                    break;
                case CallStructureType.PrefixCallPortable:
                    firstFourCharacters = DetermineMaskComponents(prefix);
                    pattern = callStructure.BuildPattern(callStructure.Prefix);
                    baseCall = prefix;
                    break;
                case CallStructureType.PrefixCallText:
                    firstFourCharacters = DetermineMaskComponents(prefix);
                    pattern = callStructure.BuildPattern(callStructure.Prefix);
                    baseCall = prefix;
                    break;
                default:
                    firstFourCharacters = DetermineMaskComponents(baseCall);
                    prefix = baseCall;
                    pattern = callStructure.BuildPattern(callStructure.BaseCall);
                    break;
            }


            // first we look in all the "." patterns for calls like KG4AA vs KG4AAA
            var prefixDataList = MatchPattern(pattern, firstFourCharacters, prefix, out bool stopCharacterFound);

            // the rank of each match, used to order the hits
            Dictionary<PrefixData, int> ranks = null;

            // now we have a list of possibilities // HG5ACZ/P
            if (prefixDataList.Count > 0)
            {
                switch (prefixDataList.Count)
                {
                    case 0:
                        break;
                    case 1:
                        matches = new HashSet<PrefixData>(prefixDataList);
                        break;
                    default:
                        ranks = new Dictionary<PrefixData, int>();
                        foreach (PrefixData prefixData in prefixDataList)
                        {
                            var primaryMaskList = prefixData.GetMaskList(firstFourCharacters.firstLetter,
                                                                         firstFourCharacters.secondLetter,
                                                                         stopCharacterFound);

                            if (RefineList(baseCall, primaryMaskList, out int rank))
                            {
                                matches.Add(prefixData);
                                ranks[prefixData] = rank;
                            }
                        }
                        break;
                }

                if (matches.Count > 0)
                {
                    mainPrefix = MatchesFound(callStructure, saveHit, matches, ranks, state);
                    return mainPrefix;
                }
            }

            mainPrefix = "";
            return mainPrefix;
        }

        /// <summary>
        /// Get the first, second, third and fourth letter of the prefix.
        /// </summary>
        /// <param name="prefix"></param>
        /// <param name="secondLetter"></param>
        /// <returns></returns>
        private (string, string, string, string) DetermineMaskComponents(string prefix)
        {
            var firstFourCharacters = (firstLetter: "", secondLetter: "", thirdLetter: "", fourthLetter: "");

            firstFourCharacters.firstLetter = prefix.Substring(0, 1);

            if (prefix.Length > 1)
            {
                firstFourCharacters.secondLetter = prefix.Substring(1, 1);
            }

            if (prefix.Length > 2)
            {
                firstFourCharacters.thirdLetter = prefix.Substring(2, 1);
            }

            if (prefix.Length > 3)
            {
                firstFourCharacters.fourthLetter = prefix.Substring(3, 1);
            }

            return firstFourCharacters;
        }

        /// <summary>
        /// Does a mask of this entry match the call? The rank is how many
        /// characters matched, from the last mask that matched.
        /// </summary>
        /// <param name="baseCall"></param>
        /// <param name="primaryMaskList"></param>
        /// <param name="matchRank"></param>
        private bool RefineList(string baseCall, List<List<string[]>> primaryMaskList, out int matchRank)
        {
            var matched = false;
            var rank = 0;
            matchRank = 0;

            foreach (List<string[]> maskList in primaryMaskList)
            {
                var position = 2;
                var isPrevious = true;

                // get smaller length
                var smaller = baseCall.Length < maskList.Count ? baseCall.Length : maskList.Count;

                for (var i = position; i < smaller; i++)
                {
                    if (Array.IndexOf(maskList[position], baseCall.Substring(i, 1)) != -1 && isPrevious)
                    {
                        rank = position + 1;
                    }
                    else
                    {
                        isPrevious = false;
                        break;
                    }
                    position += 1;
                }

                // if found with 2 chars
                if (rank.Equals(smaller) || maskList.Count == 2)
                {
                    matchRank = rank;
                    matched = true;
                }
            }

            return matched;
        }

        /// <summary>
        /// Found some matches so build the hits.
        /// </summary>
        /// <param name="callStructure"></param>
        /// <param name="fullCall"></param>
        /// <param name="saveHit"></param>
        /// <param name="mainPrefix"></param>
        /// <param name="matches"></param>
        /// <returns></returns>
        private string MatchesFound(CallStructure callStructure, bool saveHit, HashSet<PrefixData> matches,
                                    Dictionary<PrefixData, int> ranks, LookupState state)
        {
            string mainPrefix;

            if (!saveHit)
            {
                mainPrefix = matches.First().MainPrefix;
                return mainPrefix;
            }
            else
            {
                if (!MergeHits || matches.Count == 1)
                {
                    BuildHit(matches, callStructure, ranks, state);
                    mainPrefix = "";
                }
                else
                {
                    MergeMultipleHits(matches, callStructure, ranks, state);
                    mainPrefix = "";
                }

                return mainPrefix;
            }
        }

        /// <summary>
        /// Search all patterns that match. Use the IndexKeys to speed up the search.
        /// If there is not a match on the pattern, remove the last character until
        /// we get a match or run out of patterns to try.
        /// </summary>
        /// <param name="pattern"></param>
        /// <param name="firstFourCharacters"></param>
        /// <param name="prefix"></param>
        /// <param name="stopCharacterFound"></param>
        /// <returns></returns>
        private HashSet<PrefixData> MatchPattern(StringBuilder pattern, (string firstCharacter, string secondCharacter, string thirdCharacter, string fourthCharacter) firstFourCharacters, string prefix, out bool stopCharacterFound)
        {
            var prefixDataList = new HashSet<PrefixData>();

            pattern.Append(StopIndicator);
            stopCharacterFound = false;

            while (pattern.Length > 1)
            {   // see if this is a valid pattern and get the prefixDatas that match that pattern
                var patternKey = pattern.ToString();
                if (CallSignPatterns.TryGetValue(patternKey, out var query))
                {
                    // only the prefixDatas whose masks can start with these two characters
                    var candidates = GetPatternCandidates(patternKey, query,
                                                          firstFourCharacters.firstCharacter,
                                                          firstFourCharacters.secondCharacter);

                    foreach (var prefixData in candidates)
                    {
                        // shortcut to next prefixData if no match on third character
                        // (a mask shorter than three characters matches any third character)
                        if (pattern.Length >= 3
                            && !prefixData.MayMatchThird(firstFourCharacters.thirdCharacter))
                        {
                            continue;
                        }

                        // shortcut to next prefixData if no match on fourth character
                        if (pattern.Length >= 4
                           && !prefixData.MayMatchFourth(firstFourCharacters.fourthCharacter))
                        {
                            continue;
                        }

                        // now we know this prefixData may match
                        switch (pattern[pattern.Length - 1]) // last character
                        {
                            case '.':
                                prefix = prefix.Substring(0, pattern.Length - 1);
                                if (prefixData.GetSearchRank(prefix, true) != 0)
                                {
                                    prefixDataList.Add(prefixData);
                                    stopCharacterFound = true;
                                    // exit early // if we have a '.' we do not want to continue
                                    return prefixDataList;
                                }
                                break;
                            default:
                                prefix = prefix.Substring(0, pattern.Length);
                                if (prefixData.GetSearchRank(prefix, true) != 0)
                                {
                                    prefixDataList.Add(prefixData);
                                }
                                break;
                        }
                    }

                    // Stop at the longest pattern that matched. Shorter patterns
                    // compare only the start of each mask, so they would add wrong
                    // entries: UA0LQE would also match European Russia's U[A-I]##
                    // and VP2MAA England's VP2[#A-DF-LN-UW-Z].
                    if (prefixDataList.Count > 0)
                    {
                        break;
                    }
                }
                // remove last character
                // very slightly faster even though .Remove is a wrapper around Substring()
                // pattern = pattern.Substring(0, pattern.Length - 1);
                pattern.Remove(pattern.Length - 1, 1);
            }

            return prefixDataList;
        }

        /// <summary>
        /// The prefixDatas of a pattern whose index keys hold these first two
        /// characters, in the pattern's own order. A pattern can hold over a
        /// thousand prefixDatas, so testing each one for every call was most
        /// of the lookup time. Each list is built the first time it is needed
        /// and kept; the prefix data does not change after it is loaded.
        /// </summary>
        private PrefixData[] GetPatternCandidates(string patternKey, List<PrefixData> query, string first, string second)
        {
            var key = (patternKey, first, second);

            if (!PatternCandidates.TryGetValue(key, out var candidates))
            {
                var list = new List<PrefixData>();
                foreach (var prefixData in query)
                {
                    if (prefixData.PrimaryIndexKey.ContainsKey(first)
                        && prefixData.SecondaryIndexKey.ContainsKey(second))
                    {
                        list.Add(prefixData);
                    }
                }

                candidates = list.ToArray();
                PatternCandidates.TryAdd(key, candidates);
            }

            return candidates;
        }

        /// <summary>
        /// Portable prefixes are prefixes that end with "/"
        /// This looks almost identical to MatchPattern() but creates the Hit
        /// here. When it returns true it inhibits a full dictionary search.
        /// </summary>
        /// <param name="callStructure"></param>
        /// <param name="fullCall"></param>
        /// <returns></returns>
        private bool CheckForPortablePrefix(CallStructure callStructure, LookupState state)
        {
            string prefix = callStructure.Prefix;
            StringBuilder patternBuilder = new StringBuilder();

            if (callStructure.Prefix.Length == 0 || callStructure.Prefix[callStructure.Prefix.Length - 1] != '/')
            {
                //prefix = callStructure.Prefix + "/";
                prefix = $"{ callStructure.Prefix}{"/"}";
            }

            patternBuilder = callStructure.BuildPattern(prefix);

            // check cache first RA9BW/3
            //string[] array = prefix.Split();
            //var prefixDataList = GetPortablePrefixesEx(array, patternBuilder);
            var prefixDataList = GetPortablePrefixes(prefix, patternBuilder, out var searchRanks);

            if (prefixDataList.Count > 0)
            {
                if (prefixDataList.Count > 1)
                {
                    // only keep the highest ranked prefixData for portable prefixes
                    // separates VK0M from VK0H and VP2V and VP2M
                    var highestRanked = prefixDataList.OrderByDescending(x => searchRanks[x]).ToList();
                    int ranked = searchRanks[highestRanked[0]];
                    prefixDataList.Clear();

                    foreach (PrefixData prefixData in highestRanked)
                    {
                        if (searchRanks[prefixData] == ranked)
                        {
                            prefixDataList.Add(prefixData);
                        }
                    }
                }

                BuildHit(prefixDataList, callStructure, null, state);
                return true;
            }

            return false;
        }

        private HashSet<PrefixData> GetPortablePrefixesEx(string[] prefix, StringBuilder patternBuilder)
        {
            var prefixDataList = new HashSet<PrefixData>();
            var tempStorage = new HashSet<PrefixData>();

            if (PortablePrefixes.TryGetValue(patternBuilder.ToString(), out var query))
            {
                foreach (var prefixData in query)
                {
                    tempStorage.Clear();

                    if (prefixData.PrimaryIndexKey.ContainsKey(prefix[0])
                        && prefixData.SecondaryIndexKey.ContainsKey(prefix[1]))
                    {
                        // shortcut to next prefixData if no match on third character
                        if (prefix.Length >= 3
                            && !prefixData.TertiaryIndexKey.ContainsKey(prefix[2]))
                        {
                            continue;
                        }

                        // shortcut to next prefixData if no match on fourth character
                        if (prefix.Length >= 4
                           && !prefixData.QuatinaryIndexKey.ContainsKey(prefix[3]))
                        {
                            continue;
                        }

                        if (prefixData.GetSearchRank(string.Join("", prefix), false) != 0)
                        {
                            tempStorage.Add(prefixData);
                        }
                    }

                    if (tempStorage.Count != 0)
                    {
                        prefixDataList.UnionWith(tempStorage);
                        // do not exit early here
                        // VK0M/MB5KET hits Heard first and then Macquarie - VP2V/, VP2M/ also
                        //break;
                    }
                }
            }

            return prefixDataList;
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="prefix"></param>
        /// <param name="prefixDataList"></param>
        /// <param name="tempStorage"></param>
        /// <param name="patternBuilder"></param>
        private HashSet<PrefixData> GetPortablePrefixes(string prefix, StringBuilder patternBuilder, out Dictionary<PrefixData, int> searchRanks)
        {
            var prefixDataList = new HashSet<PrefixData>();
            var tempStorage = new HashSet<PrefixData>();
            searchRanks = new Dictionary<PrefixData, int>();

            if (PortablePrefixes.TryGetValue(patternBuilder.ToString(), out var query))
            {
                foreach (var prefixData in query)
                {
                    tempStorage.Clear();

                    if (prefixData.PrimaryIndexKey.ContainsKey(prefix.Substring(0, 1))
                        && prefixData.SecondaryIndexKey.ContainsKey(prefix.Substring(1, 1)))
                    {
                        // shortcut to next prefixData if no match on third character
                        if (prefix.Length >= 3
                            && !prefixData.TertiaryIndexKey.ContainsKey(prefix.Substring(2, 1)))
                        {
                            continue;
                        }

                        // shortcut to next prefixData if no match on fourth character
                        if (prefix.Length >= 4
                           && !prefixData.QuatinaryIndexKey.ContainsKey(prefix.Substring(3, 1)))
                        {
                            continue;
                        }

                        int searchRank = prefixData.GetSearchRank(prefix, false);
                        if (searchRank != 0)
                        {
                            tempStorage.Add(prefixData);
                            searchRanks[prefixData] = searchRank;
                        }
                    }

                    if (tempStorage.Count != 0)
                    {
                        prefixDataList.UnionWith(tempStorage);
                        // do not exit early here
                        // VK0M/MB5KET hits Heard first and then Macquarie - VP2V/, VP2M/ also
                        //break;
                    }
                }
            }

            return prefixDataList;
        }


        /// <summary>
        /// Build the hit and add it to the hitlist.
        /// </summary>
        /// <param name="foundItems"></param>
        /// <param name="baseCall"></param>
        /// <param name="prefix"></param>
        private void BuildHit(HashSet<PrefixData> foundItems, CallStructure callStructure,
                              Dictionary<PrefixData, int> ranks, LookupState state)
        {
            List<PrefixData> listByRank = OrderByRank(foundItems, ranks);

            foreach (PrefixData prefixData in listByRank)
            {
                Hit hit = new Hit(prefixData)
                {
                    CallSign = callStructure.FullCall
                };

                hit.CallSignFlags.UnionWith(callStructure.CallSignFlags);
                state.Hits.Add(hit);
            }
        }

        /// <summary>
        /// Order the matches by rank, then kind. Matches without a rank count as 0.
        /// </summary>
        private static List<PrefixData> OrderByRank(HashSet<PrefixData> foundItems, Dictionary<PrefixData, int> ranks)
        {
            if (foundItems.Count == 1)
            {
                return foundItems.ToList();
            }

            return foundItems.OrderByDescending(x => ranks != null && ranks.TryGetValue(x, out int rank) ? rank : 0)
                             .ThenByDescending(x => x.Kind)
                             .ToList();
        }

        /// <summary>
        /// If multiple hits are found for a call sign, merge them into a single hit.
        /// Build one hit and add all the dxcc numbers to the dxcc list. Also merge the
        /// CQ, ITU, Admin1 and Admin2 fields.  EU3DMB/R
        /// </summary>
        /// <param name="foundItems"></param>
        /// <param name="baseCall"></param>
        /// <param name="fullCall"></param>
        private void MergeMultipleHits(HashSet<PrefixData> foundItems, CallStructure callStructure,
                                       Dictionary<PrefixData, int> ranks, LookupState state)
        {
            List<PrefixData> HighestRankList = OrderByRank(foundItems, ranks);
            var highestRanked = HighestRankList[0];

            Hit hit = new Hit(highestRanked)
            {
                CallSign = callStructure.FullCall,
                IsMergedHit = true
            };

            hit.CallSignFlags.UnionWith(callStructure.CallSignFlags);

            foreach (PrefixData prefixData in HighestRankList.Skip(1))
            {
                if (hit.DXCC != prefixData.DXCC)
                {
                    hit.DXCCMerged.Add(prefixData.DXCC);
                }

                hit.ITU.UnionWith(prefixData.ITU);
                hit.CQ.UnionWith(prefixData.CQ);
                hit.CallSignFlags.UnionWith(callStructure.CallSignFlags);

                if (hit.Admin1 != prefixData.Admin1)
                {
                    hit.Admin1 = "";
                    hit.CallSignFlags.Add(CallSignFlags.AmbigPrefix); // THIS MAY BE INCORRECT
                }

                if (hit.Admin2 != prefixData.Admin2)
                {
                    hit.Admin2 = "";
                }
            }

            hit.DXCCMerged = hit.DXCCMerged.OrderBy(item => item).ToHashSet();

            state.Hits.Add(hit);
        }

        /// <summary>
        /// Check if the call area needs to be replaced and do so if necessary.
        /// If the original call gets a hit, find the MainPrefix and replace
        /// the call area with the new call area. Then do a search with that.
        /// </summary>
        /// <param name="callStructure"></param>
        /// <param name="fullCall"></param>
        private bool CheckReplaceCallArea(CallStructure callStructure, LookupState state)
        {
            // UY0KM/0
            // see if the prefix == the first digit in the BaseCall
            if (callStructure.Prefix != callStructure.BaseCall.FirstOrDefault(c => char.IsDigit(c)).ToString())
            {
                try
                {
                    string mainPrefix = SearchMainDictionary(callStructure, false, state);
                    if (mainPrefix != "")
                    {
                        callStructure.Prefix = ReplaceCallArea(mainPrefix, callArea: callStructure.Prefix);
                        callStructure.CallStructureType = callStructure.Prefix switch
                        {
                            "" => CallStructureType.Call,// M0CCA/6 - main prefix is "G", F8ATS/9 mainPrefix = "F"
                            _ => CallStructureType.PrefixCall,
                        };

                        CollectMatches(callStructure, state);
                        return true;
                    }
                }
                catch (Exception)
                {

                }
            }

            return false;
        }

        /// <summary>
        /// Replace the call area with the prefix digit.
        /// </summary>
        /// <param name="mainPrefix"></param>
        /// <param name="callArea"></param>
        /// <returns></returns>
        private string ReplaceCallArea(string mainPrefix, string callArea)
        {
            int prefixLength = 0;

            switch (mainPrefix.Length)
            {
                case 1:
                    if (OneCharPrefs.Contains(mainPrefix.First()))
                    {
                        // I9MRY/1 - mainPrefix = I --> I1
                        prefixLength = 2;
                    }
                    else if (mainPrefix.All(char.IsLetter))
                    {
                        // FA3L/6 - mainPrefix is F - shouldn't we make it F6?
                        // F1FZH/8 
                        // MA2US/1
                        //position = 99;
                        return "";
                    }
                    break;
                case 2:
                    if (OneCharPrefs.Contains(mainPrefix.First()) && XNUM_SET.Contains(mainPrefix.Skip(1).First()))
                    {
                        // W6OP/4 - main prefix = W6 --> W4
                        prefixLength = 2;
                    }
                    else
                    {
                        // AL7NS/4 - main prefix = KL --> KL4
                        prefixLength = 3;
                    }

                    break;
                default:
                    // this means the same as the case 2 statement and is never hit
                    if (OneCharPrefs.Contains(mainPrefix.First()) && XNUM_SET.Contains(mainPrefix.Skip(1).First()))
                    {
                        prefixLength = 2;
                    }
                    else
                    {
                        if (XNUM_SET.Contains(mainPrefix.Skip(2).Take(1).First()))
                        {
                            // JI3DT/6 - mainPrefix = JA3 --> JA6
                            prefixLength = 3;
                        }
                        else
                        {
                            // 3DLE/1 - mainprefix = 3DA --> 3DA1 
                            prefixLength = 4;
                        }
                    }
                    break;
            }

            //position = prefixLength;

            // append call area to mainPrefix
            return mainPrefix.Substring(0, prefixLength - 1) + callArea + "/";
            // string format is slightly slower but barely enough to tell
            //return $"{mainPrefix.Substring(0, prefixLength - 1)}{callArea}{"/"}";
        }

        /// <summary>
        /// Check for non alpha numerics other than "/"
        /// DON'T USE THIS!
        /// REGEX IS A HUGE TIME SINK - more than doubles run time
        /// </summary>
        /// <param name="strToCheck"></param>
        /// <returns></returns>
        //private Boolean IsAlphaNumeric(string strToCheck)
        //{
        //    Regex rg = new Regex(@"^[a-zA-Z0-9/]*$");
        //    return rg.IsMatch(strToCheck);

        //    //return strToCheck.All(x => char.IsLetterOrDigit(x));
        //}

    } // end class
}
