using System.IO;
using System.Reflection;

namespace CodeD.Tests
{
    public static class TestHelpers
    {
        public static string GetTestFilePath(string fileName)
        {
            var assemblyLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            return Path.Combine(assemblyLocation, "TestData", fileName);
        }

        public static string GetSampleFilePath(string fileName)
        {
            var assemblyLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var root = Path.GetFullPath(Path.Combine(assemblyLocation, "..", "..", "..", "..", ".."));
            return Path.Combine(root, "samples", fileName);
        }
    }
}
