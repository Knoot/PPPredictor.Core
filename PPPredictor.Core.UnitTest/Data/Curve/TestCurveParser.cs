using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType;
using static PPPredictor.Core.DataType.Enums;

namespace UnitTests.Data.Curve
{
    [TestClass]
    public class TestCurveParser
    {
        [TestMethod]
        public void ParseToCurveScoreSaber()
        {
            var curve = CurveParser.ParseToCurve(new CurveInfo(CurveType.ScoreSaber));
            Assert.IsInstanceOfType(curve, typeof(CustomPPPCurve));
            Assert.IsFalse(curve.IsDummy);
        }

        [TestMethod]
        public void ParseToCurveBeatLeader()
        {
            var curve = CurveParser.ParseToCurve(new CurveInfo(CurveType.BeatLeader));
            Assert.IsInstanceOfType(curve, typeof(BeatLeaderPPPCurve));
            Assert.IsFalse(curve.IsDummy);
        }

        [TestMethod]
        public void ParseToCurveLinear()
        {
            var curve = CurveParser.ParseToCurve(new CurveInfo(CurveType.Linear, new() { (1, 1), (0, 0) }, 50));
            Assert.IsInstanceOfType(curve, typeof(CustomPPPCurve));
            Assert.IsFalse(curve.IsDummy);
            var map = new PPPBeatMapInfo(new PPPBeatMapInfo(), new PPPStarRating(2));
            Assert.AreEqual(75d, curve.CalculatePPatPercentage(map, 75, false, false));
        }

        [TestMethod]
        public void InvalidSavedLinearCurveIsUnavailable()
        {
            Assert.IsTrue(CurveParser.ParseToCurve(new CurveInfo(CurveType.Linear)).IsDummy);
            Assert.IsTrue(CurveParser.ParseToCurve(new CurveInfo(CurveType.Linear, new(), 50)).IsDummy);
            Assert.IsTrue(CurveParser.ParseToCurve(new CurveInfo(CurveType.Linear, new() { (1, 1) }, 50)).IsDummy);
            Assert.IsTrue(CurveParser.ParseToCurve(new CurveInfo(CurveType.Linear, new() { (1, 1), (1, 0) }, 50)).IsDummy);
            Assert.IsTrue(CurveParser.ParseToCurve(new CurveInfo(CurveType.Linear, new() { (1, double.NaN), (0, 0) }, 50)).IsDummy);
        }

        [TestMethod]
        public void ParseToCurveBasic()
        {
            var curve = CurveParser.ParseToCurve(new CurveInfo(CurveType.Basic));
            Assert.IsInstanceOfType(curve, typeof(CustomPPPCurve));
            Assert.IsFalse(curve.IsDummy);
        }

        [TestMethod]
        public void ParseToCurveAccSaber()
        {
            var curve = CurveParser.ParseToCurve(new CurveInfo(CurveType.AccSaber));
            Assert.IsInstanceOfType(curve, typeof(CustomPPPCurve));
            Assert.IsFalse(curve.IsDummy);
        }

        [TestMethod]
        public void ParseToCurveDummy()
        {
            var curve = CurveParser.ParseToCurve(new CurveInfo(CurveType.Dummy));
            Assert.IsInstanceOfType(curve, typeof(CustomPPPCurve));
            Assert.IsTrue(curve.IsDummy);
        }
    }
}
