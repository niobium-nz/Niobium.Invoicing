using Microsoft.VisualStudio.TestTools.UnitTesting;
namespace FictionalToy;
[TestClass] public sealed class ToyTests {
  [TestMethod] public void First() => Assert.AreEqual(2, 1 + 1);
  [TestMethod] public void Second() => Assert.IsTrue(3 > 1);
}
