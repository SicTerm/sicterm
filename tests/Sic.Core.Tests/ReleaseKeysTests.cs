using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// The publishing scripts' keys come from Windows Credential Manager through scripts\Read-Credential.ps1, and from nowhere else.
/// Every credential here is a throwaway with a name of its own, deleted afterwards; the real ones are never read.
/// </summary>
public sealed class ReleaseKeysTests : IDisposable
{
    private const string FakeUser = "fake-id-0123";
    // Not ASCII only, so a reader that took the UTF-16 for anything else would not match.
    private const string FakeSecret = "Fake~Secret-é✓-4567";
    private readonly string _name = "SicTerm-Test-" + Guid.NewGuid().ToString("N");
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sic-release-keys-" + Guid.NewGuid().ToString("N"));

    public ReleaseKeysTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        CredDeleteW(_name, 1, 0);
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void ACredentialIsRead_AndPrintedItShowsNoSecret()
    {
        Save(FakeUser, FakeSecret);
        var (exit, output) = Run($$"""
            $read = & '{{RigExclusionTests.Repo("scripts", "Read-Credential.ps1")}}' -Name '{{_name}}' -UserNameHolds 'the ID' -PasswordHolds 'the key'
            $secret = [Net.NetworkCredential]::new('', $read.Password).Password
            'same: ' + ($read.UserName -ceq '{{FakeUser}}' -and $secret -ceq '{{FakeSecret}}')
            $printed = ($read | Format-List * -Force | Out-String) + ($read | Out-String) + ($read | ConvertTo-Json -WarningAction Ignore) + "$read"
            'printed: ' + $printed.Contains('{{FakeSecret}}')
            """);
        Assert.True(exit == 0, output);
        Assert.Equal(["same: True", "printed: False"], Lines(output));
    }

    [Theory]
    [InlineData(null, null, "is not in Windows Credential Manager")]
    [InlineData(FakeUser, "", "has no password in Windows Credential Manager")]
    [InlineData("", FakeSecret, "has no user name in Windows Credential Manager")]
    public void AMissingOrEmptyCredential_IsRefusedWithItsNameAndHowToMakeIt(string? user, string? secret, string problem)
    {
        if (user is not null) Save(user, secret!);
        var (_, output) = Run($$"""
            try { & '{{RigExclusionTests.Repo("scripts", "Read-Credential.ps1")}}' -Name '{{_name}}' -UserNameHolds 'the ID' -PasswordHolds 'the key' } catch { $_.Exception.Message }
            """);
        Assert.Equal([$"The credential {_name} {problem}. To make it: Credential Manager > Windows Credentials > Add a generic credential, " +
            $"with Internet or network address: {_name}; User name: the ID; Password: the key."], Lines(output));
    }

    /// <summary>Each script, with its credential's name changed to one that is missing: it stops there, before anything it could ask or send.</summary>
    [Theory]
    [InlineData("Publish-Download.ps1", "SicTerm-R2", "-Version 0.0.1 -Setup . -CheckOnly")]
    [InlineData("Publish-Store.ps1", "SicTerm-Store", "-Status")]
    public void APublishingScript_StopsWithoutItsCredential_WhateverTheEnvironmentHolds(string script, string credential, string arguments)
    {
        ScriptCopy(script, credential);
        var (_, output) = Run($$"""
            foreach ($name in 'R2_ACCOUNT_ID', 'R2_ACCESS_KEY_ID', 'R2_SECRET_ACCESS_KEY', 'STORE_TENANT_ID', 'STORE_CLIENT_ID', 'STORE_CLIENT_SECRET', 'STORE_SELLER_ID') { Set-Item "env:SICTERM_$name" 'fake' }
            try { & '{{Path.Combine(_folder, script)}}' {{arguments}} } catch { $_.Exception.Message }
            """);
        Assert.StartsWith($"The credential {_name} is not in Windows Credential Manager. To make it: ", Assert.Single(Lines(output)));
    }

    [Fact]
    public void NoScriptTakesAKeyFromTheEnvironment()
    {
        foreach (var file in Directory.EnumerateFiles(RigExclusionTests.Repo("scripts"), "*.ps1"))
            Assert.DoesNotMatch(new Regex("SICTERM_(R2_ACCESS_KEY_ID|R2_SECRET_ACCESS_KEY|STORE_CLIENT_ID|STORE_CLIENT_SECRET)"), File.ReadAllText(file));
    }

    [Fact]
    public void ASecretThatIsNoUtf16_IsRefused()
    {
        Save(FakeUser, FakeSecret, bytes: 7);
        var (_, output) = Run($$"""
            try { & '{{RigExclusionTests.Repo("scripts", "Read-Credential.ps1")}}' -Name '{{_name}}' -UserNameHolds 'the ID' -PasswordHolds 'the key' } catch { $_.Exception.Message }
            """);
        Assert.StartsWith($"The credential {_name} holds a password that is not UTF-16 text. To make it: ", Assert.Single(Lines(output)));
    }

    /// <summary>Set-PSDebug -Trace 2 prints every value a script assigns; the login still reaches R2, here a stand-in on this PC.</summary>
    [Fact]
    public void PublishDownload_TracedShowsNoSecret_AndTakesNoPersonalCurlConfiguration()
    {
        var secret = Guid.NewGuid().ToString("N");
        Save(FakeUser, secret);
        string? authorization = null;
        using var server = Serve(context =>
        {
            authorization = context.Request.Headers["Authorization"];
            context.Response.StatusCode = 404;
            context.Response.Close();
        }, out var address);
        var text = ScriptCopy("Publish-Download.ps1", "SicTerm-R2", ("https://$($env:SICTERM_R2_ACCOUNT_ID).r2.cloudflarestorage.com", address));
        Assert.Equal(3, Regex.Count(text, Regex.Escape("& $curl ")));
        Assert.Equal(3, Regex.Count(text, Regex.Escape("& $curl --disable ")));
        var output = Traced("Publish-Download.ps1", "-Version 0.0.1 -Setup . -CheckOnly");
        Assert.Contains("SET $endpoint = ", output);
        Assert.Contains("R2 accepts the token, and v0.0.1/SicTerm-win-Setup.exe is free.", output);
        Assert.Contains("Credential=" + FakeUser + "/", authorization);
        AssertNoPart(secret, output);
    }

    /// <summary>The sign-in refused or cut off, or the first request after it cut off: neither the trace, nor -Debug, nor the errors left behind hold the secret or the token.</summary>
    [Theory]
    [InlineData("sign-in refused")]
    [InlineData("sign-in cut off")]
    [InlineData("request cut off")]
    public void PublishStore_FailingShowsNeitherTheSecretNorTheToken(string failure)
    {
        string secret = Guid.NewGuid().ToString("N"), token = Guid.NewGuid().ToString("N");
        Save(FakeUser, secret);
        string? sent = null, authorization = null;
        using var server = Serve(context =>
        {
            if (context.Request.HttpMethod == "POST")
            {
                using (var reader = new StreamReader(context.Request.InputStream)) sent = reader.ReadToEnd();
                if (failure == "sign-in cut off") { context.Response.Abort(); return; }
                if (failure == "sign-in refused") context.Response.StatusCode = 401;
                context.Response.ContentType = "application/json";
                context.Response.Close(Encoding.UTF8.GetBytes(failure == "sign-in refused" ? "{\"error\":\"invalid_client\"}" : $$"""{"access_token":"{{token}}","expires_in":3600}"""), willBlock: true);
                return;
            }
            authorization = context.Request.Headers["Authorization"];
            context.Response.Abort();
        }, out var address);
        ScriptCopy("Publish-Store.ps1", "SicTerm-Store", ("https://login.microsoftonline.com", address), ("https://api.store.microsoft.com", address));
        var output = Traced("Publish-Store.ps1", "-Status -Debug");
        Assert.Contains("SET $application = ", output);
        Assert.Contains("errors: 1", output);
        Assert.Contains("client_secret=" + secret, sent);
        Assert.Equal(failure == "request cut off" ? "Bearer " + token : null, authorization);
        AssertNoPart(secret, output);
        AssertNoPart(token, output);
    }

    /// <summary>A script's copy beside the reader, with its credential's name and its addresses changed to the test's.</summary>
    private string ScriptCopy(string script, string credential, params (string Real, string Test)[] addresses)
    {
        File.Copy(RigExclusionTests.Repo("scripts", "Read-Credential.ps1"), Path.Combine(_folder, "Read-Credential.ps1"));
        var text = File.ReadAllText(RigExclusionTests.Repo("scripts", script));
        foreach (var (real, test) in addresses.Prepend(($"-Name '{credential}'", $"-Name '{_name}'")))
        {
            Assert.Contains(real, text);
            text = text.Replace(real, test);
        }
        File.WriteAllText(Path.Combine(_folder, script), text);
        return text;
    }

    /// <summary>All that a copy writes while traced, then everything PowerShell shows of the errors it left.</summary>
    private string Traced(string script, string arguments) => Run($$"""
        foreach ($name in 'R2_ACCOUNT_ID', 'STORE_TENANT_ID', 'STORE_SELLER_ID') { Set-Item "env:SICTERM_$name" 'fake' }
        Set-PSDebug -Trace 2
        try { & '{{Path.Combine(_folder, script)}}' {{arguments}} } catch { }
        Set-PSDebug -Off
        "errors: $($Error.Count)"
        if ($Error.Count) { Get-Error -Newest 9 | Out-String -Width 4000; $Error | Format-List * -Force | Out-String -Width 4000; $Error.TargetObject | Format-List * -Force | Out-String -Width 4000 }
        """).Output;

    private static void AssertNoPart(string secret, string output)
    {
        for (var at = 0; at + 8 <= secret.Length; at++) Assert.DoesNotContain(secret.Substring(at, 8), output);
    }

    private static HttpListener Serve(Action<HttpListenerContext> answer, out string address)
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            address = "http://127.0.0.1:" + ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var server = new HttpListener { Prefixes = { address + "/" } };
        server.Start();
        _ = Task.Run(async () =>
        {
            try { while (true) answer(await server.GetContextAsync()); }
            catch (Exception stopped) when (stopped is HttpListenerException or ObjectDisposedException) { }
        });
        return server;
    }

    private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private (int Exit, string Output) Run(string script)
    {
        var file = Path.Combine(_folder, "run.ps1");
        File.WriteAllText(file, script);
        var pwsh = PowerShellLocator.FindPowerShell7() ?? throw new InvalidOperationException("PowerShell 7 is needed to run the publishing scripts.");
        var start = new ProcessStartInfo(pwsh) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", file }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60_000), "The script did not finish within a minute.");
        return (process.ExitCode, output.Result + error.Result);
    }

    private void Save(string user, string secret, int? bytes = null)
    {
        var blob = Marshal.StringToHGlobalUni(secret);
        try
        {
            // Generic, and gone at sign-out should the test be stopped before it deletes it.
            var credential = new Credential { Type = 1, TargetName = _name, BlobSize = (uint)(bytes ?? secret.Length * 2), Blob = blob, Persist = 1, UserName = user };
            Assert.True(CredWriteW(ref credential, 0), "CredWriteW failed: " + Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CredWriteW(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);
}
