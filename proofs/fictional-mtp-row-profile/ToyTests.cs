using Microsoft.VisualStudio.TestTools.UnitTesting;
namespace FictionalRowToy;
[TestClass] public sealed class ToyTests
{
    [TestMethod] public void First() => Assert.AreEqual(2, 1 + 1);
    [TestMethod] public void Second() => Assert.IsTrue(3 > 1);

    [TestMethod]
    [DataRow(2, 4)]
    [DataRow(3, 6)]
    public void Row(int input, int expected) => Assert.AreEqual(expected, input + input);
}
