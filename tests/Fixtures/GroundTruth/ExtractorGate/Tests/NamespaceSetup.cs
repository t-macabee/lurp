using NUnit.Framework;

namespace ExtractorGate.Tests.Setup
{
    [SetUpFixture]
    public class NamespaceSetup
    {
        [OneTimeSetUp]
        public void Start() { _ = new App.Calculator(); }
    }
}

namespace ExtractorGate.Tests.Setup.Nested
{
    public class NamespaceTests
    {
        [Test]
        public void Runs() { }
    }
}
