using System.Diagnostics;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

internal static class TestFilesystemLink
{
    internal static async Task CreateDirectoryLinkAsync(string link, string target, CancellationToken token)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList =
                    {
                        "-NoProfile", "-NonInteractive", "-Command",
                        "$ErrorActionPreference = 'Stop'; $null = New-Item -ItemType Junction -Path $env:FISCAL_TEST_LINK -Target $env:FISCAL_TEST_TARGET"
                    }
                };
                startInfo.Environment["FISCAL_TEST_LINK"] = link;
                startInfo.Environment["FISCAL_TEST_TARGET"] = target;
                using var process = Process.Start(startInfo)!;
                await process.WaitForExitAsync(token);
                Assert.SkipWhen(process.ExitCode != 0, "The test volume does not support Windows junctions.");
            }
            else
            {
                Directory.CreateSymbolicLink(link, target);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("The test host does not permit directory symbolic links.");
        }
    }
}
