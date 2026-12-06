using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableTypedCliTests
{
    [Fact]
    public void CompileLibraryLinkAndRunWithoutNativeCodegen()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ubytec-typed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string provider = Path.Combine(folder, "provider.ubc");
            string consumer = Path.Combine(folder, "consumer.ubc");
            string lib = Path.Combine(folder, "provider.ubcm");
            string exe = Path.Combine(folder, "consumer.ubcm");
            string linked = Path.Combine(folder, "linked.ubcm");
            File.WriteAllText(provider, """
                export Read as readValue
                module (name:"provider",version:"0.1",author:"Ubytec")
                {
                    func Read(t_int64& x) -> t_int64
                    {
                        return @@x;
                    }
                }
                """);
            File.WriteAllText(consumer, """
                import Read from provider.readValue (t_int64& read) -> t_int64
                module (name:"consumer",version:"0.1",author:"Ubytec")
                {
                    func Main() -> t_int64
                    {
                        t_int64 x 42;
                        return Read(x);
                    }
                }
                """);
            Assert.Equal(0, CommandLineDriver.Run(["--compile-typed", provider, "-o", lib, "--library"]));
            Assert.Equal(0, CommandLineDriver.Run(["--compile-typed", consumer, "-o", exe]));
            Assert.Equal(0, CommandLineDriver.Run(["--verify-module", lib]));
            Assert.Equal(1, CommandLineDriver.Run(["--run-typed", lib]));
            Assert.Equal(1, CommandLineDriver.Run(["--run-typed", exe]));
            Assert.Equal(0, CommandLineDriver.Run(["--link-typed", "consumer", "-o", linked,
                "consumer=" + exe, "provider=" + lib]));
            Assert.Equal(0, CommandLineDriver.Run(["--run-typed", linked]));
            Assert.Equal(42L, PortableTypedBinary.RunModule(File.ReadAllBytes(linked)).Value!.Value.Bits);
            Assert.Equal(1, CommandLineDriver.Run(["--compile-typed", provider, "-o", provider, "--library"]));
            Assert.Empty(Directory.GetFiles(folder, "*.nasm"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
