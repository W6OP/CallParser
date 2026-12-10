using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using W6OP.CallParser;

namespace CallParserUnitTest
{
    /// <summary>
    /// Batch lookups run in parallel. They must give the same hits as single
    /// lookups, in the order of the list, on every run. A lookup must not
    /// change anything a later lookup sees.
    /// </summary>
    [TestClass]
    public class BatchLookupTests
    {
        private static CallLookUp callLookUp;

        [ClassInitialize]
        public static void LoadPrefixFile(TestContext context)
        {
            var prefixFileParser = new PrefixFileParser();
            prefixFileParser.ParsePrefixFile("");
            callLookUp = new CallLookUp(prefixFileParser);
        }

        private static string Describe(Hit hit)
        {
            return hit.CallSign + " " + hit.Country + " " + hit.DXCC + " "
                + string.Join(",", hit.CallSignFlags.OrderBy(f => f))
                + " cq " + string.Join(",", hit.CQ.OrderBy(z => z))
                + " itu " + string.Join(",", hit.ITU.OrderBy(z => z));
        }

        /// <summary>
        /// A mix of plain, portable, call area, ambiguous, repeated and invalid calls.
        /// </summary>
        private static List<string> MixedCalls()
        {
            string[] calls =
            {
                "W6OP", "W6OP/P", "W6OP", "K6T/B", "K6T", "IG0NFU", "UA0LQE", "VP2MAA",
                "RY1A/8", "RW3BO/7", "VP8/G4ABC", "KH6LC/QRP", "KL7AA", "DL1ABC/MM",
                "G4ABC", "VK0M/MB5KET", "4U1UN", "IG0NFU", "", "/", "@#$", "W6 OP",
                "JA1ABC", "VE3ABC/W2", "F5ABC/P", "EA8/DL1ABC", "W6OP"
            };

            // repeat the list so the parallel threads overlap on the same calls
            var list = new List<string>();
            for (int i = 0; i < 200; i++)
            {
                list.AddRange(calls);
            }
            return list;
        }

        [TestMethod]
        public void FlagsOfOneCallDoNotCarryOverToTheNext()
        {
            Assert.IsTrue(callLookUp.LookUpCall("W6OP/P").All(h => h.CallSignFlags.Contains(CallSignFlags.Portable)));
            Assert.IsTrue(callLookUp.LookUpCall("K6T/B").All(h => h.CallSignFlags.Contains(CallSignFlags.Beacon)));

            foreach (var hit in callLookUp.LookUpCall("W6OP").Concat(callLookUp.LookUpCall("K6T")))
            {
                Assert.AreEqual(0, hit.CallSignFlags.Count, Describe(hit));
            }
        }

        [TestMethod]
        public void BatchGivesTheSameHitsAsSingleLookupsInListOrder()
        {
            var calls = MixedCalls();

            var expected = new List<string>();
            foreach (var call in calls)
            {
                try
                {
                    expected.AddRange(callLookUp.LookUpCall(call).Select(Describe));
                }
                catch (Exception)
                {
                    // invalid call - the batch skips it
                }
            }

            var actual = callLookUp.LookUpCall(calls).Select(Describe).ToList();

            CollectionAssert.AreEqual(expected, actual);
        }

        [TestMethod]
        public void BatchGivesTheSameResultEveryRun()
        {
            var calls = MixedCalls();
            var first = callLookUp.LookUpCall(calls).Select(Describe).ToList();

            for (int run = 0; run < 5; run++)
            {
                CollectionAssert.AreEqual(first, callLookUp.LookUpCall(calls).Select(Describe).ToList(), "run " + run);
            }
        }

        [TestMethod]
        public void RepeatedCallInBatchKeepsAllItsHits()
        {
            var hits = callLookUp.LookUpCall(new List<string> { "IG0NFU", "IG0NFU" }).ToList();

            CollectionAssert.AreEqual(new[] { "Italy", "Italy", "Sardinia", "Sardinia" },
                                      hits.Select(h => h.Country).OrderBy(c => c).ToList());
        }
    }
}
