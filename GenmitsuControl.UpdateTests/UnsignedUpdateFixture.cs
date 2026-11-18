using System.Diagnostics;
using System.Text.Json;

// Windows ships this C# compiler with .NET Framework and Windows PowerShell.
// The fixture runs standalone, with real Win32 product/version resources.
internal static class UnsignedUpdateFixture
{
    internal static async Task<byte[]> BuildAsync(string product, string version)
    {
        var directory = Directory.CreateTempSubdirectory("MillBeam-update-fixture-");
        var source = Path.Combine(directory.FullName, "fixture.cs");
        var exe = Path.Combine(directory.FullName, "MillBeam.exe");
        try
        {
            await File.WriteAllTextAsync(source, $$"""
                using System.IO;
                using System.Reflection;
                using System.Threading;
                [assembly: AssemblyProduct({{JsonSerializer.Serialize(product)}})]
                [assembly: AssemblyInformationalVersion({{JsonSerializer.Serialize(version)}})]
                internal class Fixture
                {
                    static void Main(string[] args)
                    {
                        if (args.Length == 1 && args[0] == "--wait") Thread.Sleep(60000);
                        else File.WriteAllText(Assembly.GetExecutingAssembly().Location + ".started", {{JsonSerializer.Serialize(version)}});
                    }
                }
                """);
            var compiler = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe"),
                WorkingDirectory = directory.FullName, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true
            };
            foreach (var arg in new[] { "/nologo", "/target:winexe", "/out:" + exe, source }) compiler.ArgumentList.Add(arg);
            using var process = Process.Start(compiler) ?? throw new IOException("Cannot start the unsigned fixture compiler.");
            string diagnostics = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new IOException("Cannot compile the unsigned update fixture. " + diagnostics);
            return await File.ReadAllBytesAsync(exe);
        }
        finally
        {
            File.Delete(source);
            File.Delete(exe);
            directory.Delete();
        }
    }
}
