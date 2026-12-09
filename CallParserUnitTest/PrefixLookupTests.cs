using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using W6OP.CallParser;

namespace CallParserUnitTest
{
    /// <summary>
    /// Offline prefix lookups that must give exactly one, correct country.
    /// UA0LQE and VP2MAA used to get a second, wrong hit (Russia (Eu),
    /// England) from shorter patterns, and that wrong hit came first.
    /// </summary>
    [TestClass]
    public class PrefixLookupTests
    {
        private static CallLookUp callLookUp;

        [ClassInitialize]
        public static void LoadPrefixFile(TestContext context)
        {
            var prefixFileParser = new PrefixFileParser();
            prefixFileParser.ParsePrefixFile("");
            callLookUp = new CallLookUp(prefixFileParser);
        }

        private static void AssertSingleHit(string callSign, string country, int dxcc)
        {
            var hits = callLookUp.LookUpCall(callSign).ToList();
            string found = string.Join(", ", hits.Select(h => h.Country + " " + h.DXCC));

            Assert.AreEqual(1, hits.Count, callSign + " hits: " + found);
            Assert.AreEqual(country, hits[0].Country, callSign);
            Assert.AreEqual(dxcc, hits[0].DXCC, callSign);
        }

        [TestMethod]
        public void UA0CallIsAsiaticRussiaOnly()
        {
            AssertSingleHit("UA0LQE", "Russia (As)", 15);
            AssertSingleHit("RA0ACM", "Russia (As)", 15);
        }

        [TestMethod]
        public void VP2MCallIsMontserratOnly()
        {
            AssertSingleHit("VP2MAA", "Montserrat", 96);
        }

        [TestMethod]
        public void OtherVP2PrefixesAreNotEngland()
        {
            AssertSingleHit("VP2EAA", "Anguilla", 12);
            AssertSingleHit("VP2VI", "British Virgin Is.", 65);
        }

        [TestMethod]
        public void SpecialPrefixesAreNotTheirParentCountry()
        {
            AssertSingleHit("4U1UN", "UN HQ (New York)", 289);
            AssertSingleHit("RA2F", "Kaliningradskaya Obl.", 126);
            AssertSingleHit("GB7Z", "England", 223);
        }

        [TestMethod]
        public void SharedItalianPrefixGivesSameHitsWhateverTheSuffix()
        {
            // The prefix list puts IG0 in both Italy (I0) and Sardinia. The
            // answer must not depend on the letters after the prefix.
            foreach (string call in new[] { "IG0NFU", "IG0VTP", "IG0AAA", "IG0ZZZ" })
            {
                var countries = callLookUp.LookUpCall(call).Select(h => h.Country).OrderBy(c => c).ToList();
                CollectionAssert.AreEqual(new[] { "Italy", "Sardinia" }, countries, call);
            }
        }

        [TestMethod]
        public void CallAreaSuffixGivesThatRegion()
        {
            AssertSingleHit("RY1A/8", "Russia (As)", 15);
            AssertSingleHit("RW3BO/7", "Russia (Eu)", 54);
        }

        [TestMethod]
        public void CommonCallsStillResolve()
        {
            AssertSingleHit("W6OP", "United States of America", 291);
            AssertSingleHit("KH6LC", "Hawaii", 110);
            AssertSingleHit("KL7AA", "Alaska", 6);
        }
    }
}
