using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Sic.Core.Consult;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SecretScannerTests
{
    private const string Mark = SecretScanner.HiddenMark;

    // Nobody's: put together here, so that no whole one stands in this file.
    private const string AzureKey = "Zm9vYmFyMDEyMzQ1Njc4OWFiY2RlZmdoaWprbG1ub3Bx" + "cnN0dXZ3eHl6QUJDREVGR0hJSktMTU5PUFFSU1RVVg+/==";
    private const string Signature = "aB3dE5fG7hJ9kL1mN3pQ5rS7tU9v" + "W1xY3zA5bC7dE%2FfG%3D";
    private const string AwsSecret = "wJalrXUtnFEMI/K7MDENG/" + "bPxRfiCYEXAMPLEKEY";
    private const string AwsSession = "IQoJb3JpZ2luX2VjEXAMPLE" + "//////////wEaCXVzLWVhc3QtMSJHMEUCIQD";
    private const string VaultBody = "CAESIJ0123456789" + "abcdefghijKLMN_op-qr";
    private const string OldVault = "s." + "AbCdEf0123456789GhIjKlMn";
    private const string PrivateKeyData = "LS0tLS1CRUdJTiBSU0EgUFJJVkFURSBL" + "RVktLS0tLQpNSUlFcEFJQkFBS0NBUUVB==";

    /// <summary>What goes, given as <c>{0}</c>'s value: everything around it stays.</summary>
    private static void Hides(string around, string secret)
    {
        var text = around.Replace("{0}", secret, StringComparison.Ordinal);
        Assert.Equal(SecretVerdict.Found, SecretScanner.Look(text));
        Assert.Equal((around.Replace("{0}", Mark, StringComparison.Ordinal), 1), SecretScanner.Redact(text));
        // The mark is no secret, nor is the name before it.
        Assert.Equal(SecretVerdict.Clear, SecretScanner.Look(SecretScanner.Redact(text).Text));
    }

    [Theory]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=stdemo01;AccountKey={0};EndpointSuffix=core.windows.net")]
    [InlineData("AccountKey={0}")]
    [InlineData("AccountEndpoint=https://demo1.documents.azure.com:443/;AccountKey={0};")]
    [InlineData("Endpoint=sb://demo1.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey={0};EntityPath=orders")]
    [InlineData("HostName=hub1.azure-devices.net;DeviceId=d1;SharedAccessKey={0}")]
    [InlineData("""{ "AzureWebJobsStorage": "AccountName=a1;AccountKey={0}" }""")]
    [InlineData("""{ "accountKey": "{0}" }""")]
    [InlineData("""{\"AccountKey\": \"{0}\"}""")]
    [InlineData("export AZURE_STORAGE_KEY={0}")]
    [InlineData("$env:ARM_ACCESS_KEY = '{0}'")]
    [InlineData("storage_account_access_key = \"{0}\"")]
    public void AzureKeys(string around) => Hides(around, AzureKey);

    [Theory]
    [InlineData("https://stdemo01.blob.core.windows.net/c/f.txt?sv=2022-11-02&ss=b&srt=sco&sp=rl&se=2026-01-01T00:00:00Z&spr=https&sig={0}")]
    [InlineData("curl \"https://stdemo01.blob.core.windows.net/c?sig={0}&se=2026-01-01&sr=c&sp=r\" -o out")]
    [InlineData("sv=2022-11-02&sr=b&sig={0}")]
    [InlineData("?sv=2022-11-02&amp;sr=b&amp;sig={0}&amp;sp=r")]
    [InlineData("""{"url":"https://x.blob.core.windows.net/c?sv=2022-11-02\u0026sr=b\u0026sig={0}\u0026sp=r"}""")]
    [InlineData("BlobEndpoint=https://a1.blob.core.windows.net/;SharedAccessSignature=sv=2022-11-02&ss=b&sig={0}")]
    [InlineData("SharedAccessSignature sr=hub1.azure-devices.net&sig={0}&se=1767225600&skn=owner")]
    public void AzureSharedAccessSignatures(string around) => Hides(around, Signature);

    [Theory]
    [InlineData("https://example.com/verify?doc=1&sig={0}")]
    [InlineData("https://example.com/verify?sig={0}&user=me")]
    // Of another parameter's name, not of the shared access signature's own.
    [InlineData("https://example.com/verify?msr=1&use=2&sig={0}")]
    [InlineData("sv=1 and elsewhere sig={0}")]
    public void ASignatureOfSomethingElse_Stays(string around) => Stays(around.Replace("{0}", Signature, StringComparison.Ordinal));

    [Theory]
    [InlineData("aws_secret_access_key = {0}")]
    [InlineData("export AWS_SECRET_ACCESS_KEY={0}")]
    [InlineData("$env:AWS_SECRET_ACCESS_KEY=\"{0}\"")]
    [InlineData("aws configure set aws_secret_access_key {0}")]
    [InlineData("""  "SecretAccessKey": "{0}",""")]
    [InlineData("ENV AWS_SECRET_ACCESS_KEY {0}")]
    public void AwsSecretKeys(string around) => Hides(around, AwsSecret);

    [Theory]
    [InlineData("aws_session_token = {0}")]
    [InlineData("export AWS_SESSION_TOKEN={0}")]
    [InlineData("aws configure set aws_session_token {0}")]
    [InlineData("""  "SessionToken": "{0}",""")]
    public void AwsSessionTokens(string around) => Hides(around, AwsSession);

    [Fact]
    public void AwsCredentialsFile_LosesEachSecret()
    {
        const string id = "AKIA" + "IOSFODNN7EXAMPLE";
        Assert.Equal(($"[default]\naws_access_key_id = {Mark}\naws_secret_access_key = {Mark}\naws_session_token = {Mark}\nregion = us-east-1\n", 3),
            SecretScanner.Redact($"[default]\naws_access_key_id = {id}\naws_secret_access_key = {AwsSecret}\naws_session_token = {AwsSession}\nregion = us-east-1\n"));
    }

    [Theory]
    [InlineData("hvs.")]
    [InlineData("hvb.")]
    [InlineData("hvr.")]
    public void VaultTokens(string prefix)
    {
        Hides("Your token is {0} until it expires.", prefix + VaultBody);
        Hides("export VAULT_TOKEN={0}", prefix + VaultBody);
    }

    [Theory]
    [InlineData("export VAULT_TOKEN={0}")]
    [InlineData("$env:VAULT_TOKEN = \"{0}\"")]
    [InlineData("curl -H \"X-Vault-Token: {0}\" https://127.0.0.1:8200/v1/secret")]
    [InlineData("vault login {0}")]
    [InlineData("the vault gave out {0} for this")]
    public void OlderVaultTokens(string around) => Hides(around, OldVault);

    [Fact]
    public void OlderVaultTokens_AreOnlyTheVaults()
    {
        Stays("the build made " + OldVault + " here");
        Stays("the vault is on the line above\n" + OldVault);
        // A member's name, no digit in it.
        Stays("vault.Add(s.CustomerNameAndAddressOnl);");
        Hides("VAULT_TOKEN={0}", "s." + "AbCdEfGhIjKlMnOpQrStUvWx");
    }

    [Fact]
    public void Kubeconfig_LosesItsPrivateKeyAndTokens_AndKeepsItsCertificates()
    {
        const string certificate = "LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0tCk1JSUM1";
        const string file = """
            apiVersion: v1
            clusters:
            - cluster:
                certificate-authority-data: {cert}
                server: https://10.0.0.1:6443
            users:
            - name: admin
              user:
                client-certificate-data: {cert}
                client-key-data: {key}
            - name: robot
              user:
                token: {token}
            - name: basic
              user:
                username: admin
                password: {password}
            """;
        string With(string key, string token, string password) => file.Replace("{cert}", certificate).Replace("{key}", key).Replace("{token}", token).Replace("{password}", password);
        Assert.Equal((With(Mark, Mark, Mark), 3), SecretScanner.Redact(With(PrivateKeyData, "k8s0123456789abcdefToken", "Winter!Coat")));
    }

    [Theory]
    [InlineData("""{"client-key-data": "{0}"}""", PrivateKeyData)]
    [InlineData("  password: {0}\n", "aHVudGVyaHVudGVy" + "Cg==")]
    [InlineData("curl -H 'X-Forward: Bearer {0}' https://10.0.0.1", "0123456789abcdefghijKLMNOP")]
    [InlineData("authorization: bearer {0}", "0123456789abcdefghijKLMNOP")]
    public void KubernetesValues(string around, string secret) => Hides(around, secret);

    [Theory]
    [InlineData("ARM_CLIENT_SECRET={0}")]
    [InlineData("export AZURE_CLIENT_SECRET='{0}'")]
    [InlineData("client_secret = \"{0}\"")]
    [InlineData("""  "clientSecret": "{0}",""")]
    [InlineData("TF_VAR_client_secret={0}")]
    [InlineData("TF_VAR_admin_password={0}")]
    [InlineData("TF_VAR_api_token={0}")]
    // The word stands within the name.
    [InlineData("TF_VAR_secret_value={0}")]
    [InlineData("$env:TF_VAR_db_password_prod = \"{0}\"")]
    [InlineData("TF_VAR_token_ci={0}")]
    public void ServicePrincipalsAndTerraform(string around)
    {
        Hides(around, "Abc8Q~0123456789abcdefghij.KLMNOP_qr");
        // No digit in it, but nothing code would have.
        Hides(around, "AbcQ~defghijklm");
    }

    [Theory]
    [InlineData("Server=tcp:sql1.database.windows.net;User ID=app;Password={0};Encrypt=True", "Winter!Coat")]
    [InlineData("Server=sql1;Uid=app;Pwd={0};", "Winter2026")]
    [InlineData("Server=sql1;Uid=app;Pwd={0}", "Winter!Coat")]
    // What would end a word of code does not end a password there, so no end of it is left.
    [InlineData("Server=sql1;Password={0};Database=d", "ab1(cd{ef}gh,ij")]
    [InlineData("var c = \"Server=sql1;Password={0}\";", "ab1<cd>efgh")]
    [InlineData("password: \"{0}\"", "ab1(cd;ef,gh")]
    [InlineData("password = '{0}'", "ab1(cd;ef,gh")]
    [InlineData("""{\"password\": \"{0}\"}""", "ab1(cd;ef,gh")]
    public void Passwords(string around, string secret) => Hides(around, secret);

    [Theory]
    [InlineData("password: \"{0}\"", "Correct Horse Battery7!")]
    [InlineData("password: \"{0}\"", "MyGreat77 SecretPhrase")]
    [InlineData("password: \"{0}\"", "Correct Horse Battery!")]
    [InlineData("password = '{0}' # the old one", "MyGreat77 SecretPhrase")]
    [InlineData("$password = \"{0}\"; Connect", "MyGreat77 (Secret; Phrase), all <of> {it}")]
    // The other quote is a character as any.
    [InlineData("password: \"{0}\"", "it's Winter 2026 'again'")]
    [InlineData("password: '{0}'", "say \"Winter\" 2026")]
    // Their own, escaped or doubled.
    [InlineData("\"password\": \"{0}\", \"user\": \"me\"", """My \"great\" 77 Phrase""")]
    [InlineData("password = '{0}', user = 'me'", """it\'s Winter 2026""")]
    [InlineData("password: '{0}'", "it''s Winter 2026")]
    [InlineData("$password = \"{0}\"", "a `\"great`\" 77 Phrase")]
    [InlineData("\"password\": \"{0}\"", """ends in 77 \\""")]
    // JSON within a string.
    [InlineData("""{\"password\": \"{0}\", \"user\": \"me\"}""", """it's My \\\"great\\\" 77 Phrase""")]
    [InlineData("Server=sql1;Password=\"{0}\";Database=d", "MyGreat77; SecretPhrase")]
    [InlineData("export ARM_CLIENT_SECRET='{0}'", "MyGreat77 SecretPhrase")]
    // Found by its first word, by a name of any kind: the rest goes with it.
    [InlineData("api_key: \"{0}\"", "abc12345 (and) the rest")]
    [InlineData("\"token\": \"{0}\"", "abc12345,and the rest")]
    [InlineData("""{\"token\": \"{0}\"}""", "abc12345 and the rest")]
    public void AValueInQuotes_GoesToTheirEnd(string around, string secret) => Hides(around, secret);

    /// <summary>JSON in JSON in JSON: each time every backslash is two, and every quote has one more.</summary>
    [Fact]
    public void AValueInQuotes_EndsWithItsOwn_HoweverDeep()
    {
        var around = """{"password": "{0}", "user": "me"}""";
        var secret = "My \\\"great\\\" 77 Phrase";
        for (var deep = 0; deep < 4; deep++)
        {
            Hides(around, secret);
            around = "{\"log\": \"" + Escaped(around) + "\"}";
            secret = Escaped(secret);
        }
        static string Escaped(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    [Fact]
    public void NestedQuotes_AreReadAtOnce()
    {
        SecretScanner.Redact("password: \"warm\"");
        string[] texts =
        [
            "password: \"" + string.Concat(Enumerable.Repeat("\\\\\\\"", 38)) + "\"",
            "{\\\"password\\\": \\\"" + string.Concat(Enumerable.Repeat("\\\\\\\"", 38)) + "\\\"}",
            "{\\\"password\\\": \\\"" + string.Concat(Enumerable.Repeat("\\\\\\\"", 38)),
            "password: '" + new string('\\', 160),
            "password: '" + new string('\'', 160),
            "password: \"" + string.Concat(Enumerable.Repeat("`\"", 80))
        ];
        foreach (var text in texts)
        {
            Within(100, text, () => Assert.Equal((SecretVerdict.Clear, (text, 0)), (SecretScanner.Look(text), SecretScanner.Redact(text))));
        }
    }

    /// <summary>Short texts of nothing but what the patterns look for, in any order: none may take one of them long.</summary>
    [Fact]
    public void NoShortText_TakesLong()
    {
        string[] parts = ["password", "token", "api_key", "client-key-data", ": ", "=", "\"", "'", "\\", "\\\\\\\"", "`", " ", "\n", "\n  ", "|", "a", "A1", "!", "@", "${", "(", ")", "](", "[", "&", "?", "#", ";",
            "Server=a", "param x", "variable \"secret\" {", "default = ", "sensitive = true", "}", "https://a.b/c?", "sig=", "sv=1&", "vault s.", "Bearer ", "\\u0026", "QUJDREVGR0hJSktMTU5PUFFS=="];
        var random = new Random(20261230);
        SecretScanner.Redact("warm");
        for (var i = 0; i < 4000; i++)
        {
            var text = string.Concat(Enumerable.Range(0, 60).Select(_ => parts[random.Next(parts.Length)]));
            Within(200, text, () => Assert.NotEqual((Mark, 1), SecretScanner.Redact(text)));
        }
    }

    [Theory]
    [InlineData("param adminPassword string = '{0}'")]
    [InlineData("variable \"login\" {\n  sensitive = true\n  default = \"{0}\"\n}")]
    [InlineData("password: '{0}'")]
    [InlineData("Server=a;Password={0};Database=test")]
    public void APassword_MayBeginAsAReferenceDoes(string around)
    {
        Hides(around, "@StrongP455word");
        Hides(around, "@Winter2026!");
        if (around.StartsWith("Server", StringComparison.Ordinal)) return;
        Hides(around, "$trongP455word");
        Hides(around, "%Winter2026!");
        Hides(around, "{Winter2026!");
        Hides(around, "/Winter2026!");
        Hides(around, "ChangeOfSeason2026!");
    }

    [Theory]
    [InlineData("Server=a;Password={0};Database=test")]
    [InlineData("Password={0};Server=a")]
    [InlineData("Data Source=a;User ID=me;Pwd={0}")]
    [InlineData("var c = \"Server=a;Password={0}\";")]
    [InlineData("{\\\"c\\\": \\\"Server=a;Password={0}\\\"}")]
    [InlineData("  \"Default\": \"Host=a;Port=1;Username=me;Password={0};\",")]
    public void APasswordInAConnectionString_GoesToTheSemicolon(string around)
    {
        Hides(around, "MyGreat77 SecretPhrase");
        Hides(around, "My  Great! Secret (Phrase), it's");
    }

    [Theory]
    [InlineData("!StrongPassword")]
    [InlineData("$Winter2026!")]
    [InlineData("$Winter2026! SecretPhrase")]
    [InlineData("{MyGreat77; SecretPhrase}")]
    [InlineData("{My}}Great;77}")]
    [InlineData("{say \"it's\"; 77 Times}")]
    [InlineData("{Winter2026!")]
    [InlineData("{0}Winter2026!")]
    [InlineData("${Winter2026!")]
    [InlineData("~Winter2026")]
    [InlineData("/Winter2026")]
    [InlineData("=>Winter2026")]
    [InlineData("%Winter2026")]
    [InlineData("<Winter2026")]
    [InlineData("^Winter2026")]
    [InlineData("#StrongPassword")]
    [InlineData("Winter&amp;2026&#59;Coat")]
    public void APasswordInAConnectionString_MayBeAnything(string secret)
    {
        // Not by {0}: some have it in them.
        foreach (var (before, after) in new[]
        {
            ("Server=db;Password=", ";Database=test"), ("Server=db;Pwd=", ";Database=test"), ("Server=db;PWD = ", " ; Encrypt=yes"), ("Password=", ";Server=db"), ("Server=db;Password=", ""),
            ("Server=db;Password=", "\r\nnext"), ("<add connectionString=\"Server=db;Password=", ";\" />"), ("Driver={ODBC Driver 18 for SQL Server};Server=db;PWD=", ";Encrypt=yes")
        })
            Assert.Equal((before + Mark + after, 1), SecretScanner.Redact(before + secret + after));
    }

    [Theory]
    [InlineData("Driver={ODBC Driver 18 for SQL Server};Server=db;PWD={0};Encrypt=yes", "{MyGreat77}")]
    [InlineData("DB_PASSWORD={0}", "!StrongPassword")]
    [InlineData("connectionString=&quot;Server=db;Password={0}&quot; x=1", "Winter2026!")]
    public void MorePasswords(string around, string secret) => Hides(around, secret);

    /// <summary>By the rules of the string and not of code: a doubled quote is one of the value's own, a backslash is nothing special, and it may begin with anything.</summary>
    [Theory]
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", ";Spring2026")]
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", " Spring 2026")]
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", "Spring\"\"20;26")]
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", "\"\"Spring2026")]
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", "Spring2026\\")]
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", "Spring;2026\\")]
    // As code between two texts looks, with no text around it.
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", " Spring2026 ")]
    [InlineData("Server=db;Pwd=\"{0}\";Database=test", "+Spring2026+")]
    [InlineData("Server=\"db 1\";Pwd=\"{0}\";Database=test", " + Spring2026 + ")]
    [InlineData("Server=db;Pwd='{0}';Database=test", "\"+Spring2026+\"")]
    [InlineData("it's Server=db;Pwd='{0}'", " Spring2026 ")]
    [InlineData("var c = \"Server=db;Pwd='{0}';\";", "+Spring2026+")]
    [InlineData("var a = \"x\\\"\";\nServer=db;Pwd=\"{0}\"", " Spring2026 ")]
    [InlineData("{\"c\": \"Server=db;Pwd=\\\"{0}\\\";Database=test\"}", "+Spring2026+")]
    [InlineData("Server=db;Password='{0}';Database=test", ";Spring2026")]
    [InlineData("Server=db;Password='{0}';Database=test", " Spring 2026")]
    [InlineData("Server=db;Password='{0}';Database=test", "''Spring;2026")]
    [InlineData("Server=db;Password='{0}';Database=test", "Spring;2026\\")]
    [InlineData("Password = \"{0}\" ; Server=db", ";Spring2026\\")]
    [InlineData("Server=db;PWD='{0}'", ";Spring2026")]
    [InlineData("Server=db;PWD='{0}'\r\nnext", ")Spring2026")]
    [InlineData("var c = \"Server=db;Pwd='{0}';\";", ";Spring2026\\")]
    [InlineData("{\"c\": \"Server=db;Pwd=\\\"{0}\\\";Database=test\"}", ";Spring2026")]
    [InlineData("{\"c\": \"Server=db;Pwd=\\\"{0}\\\";Database=test\"}", ";Spring2026\\\\")]
    [InlineData("{\"c\": \"Server=db;Pwd=\\\"{0}\\\"\"}", ";Spring\\\"\\\"2026")]
    public void APasswordInTheQuotesOfAConnectionString_IsReadByItsRules(string around, string secret)
    {
        Assert.Equal(SecretVerdict.Found, SecretScanner.Look(around.Replace("{0}", secret)));
        Assert.Equal((around.Replace("{0}", Mark), 1), SecretScanner.Redact(around.Replace("{0}", secret)));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ABlock_GoesWhole_BlankLinesAndAll(string end)
    {
        const string line = "LS0tLS1CRUdJTiBSU0EgUFJJVkFURSBL";
        var around = "  user:" + end + "    client-key-data: |" + end + "{0}" + end + "    username: admin" + end + end + "other: 1" + end;
        var lines = "RVktLS0tLQpNSUlFcEFJQkFB" + end + end + "   " + end + "      QUFB" + end + "        QUJD QUJD==";
        Hides(around.Replace("{0}", "      {0}"), line + end + "      " + lines);
        // Also before its first line.
        Hides(around.Replace("{0}", end + "      {0}"), line + end + end + "      " + lines);
        // In a list the next name is as far in as the key.
        Hides("- client-key-data: |" + end + "    {0}" + end + "  username: admin", line + end + end + "    QUFB");
    }

    [Theory]
    [InlineData("param apiKey string = '{0}'")]
    [InlineData("param signingKey string = '{0}'")]
    [InlineData("param storage_master_key string = '{0}'")]
    [InlineData("param sshPrivateKey string = '{0}'")]
    [InlineData("param primaryAccessKeyValue string = '{0}'")]
    public void BicepKeys(string around) => Hides(around, "Winter2026!");

    [Fact]
    public void AValueInQuotesThatNeverEnd_GoesToTheLines() =>
        Assert.Equal(($"password: \"{Mark}\nnext", 1), SecretScanner.Redact("password: \"MyGreat77 SecretPhrase\nnext"));

    [Theory]
    [InlineData("aws_secret_access_key = {0}")]
    [InlineData("aws configure set aws_secret_access_key {0}")]
    [InlineData("[default]\naws_secret_access_key={0}\nregion = us-east-1")]
    public void AwsSecretKeys_WithoutDigits(string around)
    {
        Hides(around, "abcdEFGHijkl/MNOPqrst" + "UVWXyzab/cdefGHIJkl");
        Hides(around, "abcdEFGHijklMMNOPqrst" + "UVWXyzabNcdefGHIJkl");
    }

    [Theory]
    [InlineData("@secure()\nparam adminPassword string = '{0}'")]
    [InlineData("param sqlSecret string = '{0}'")]
    [InlineData("param storageKey string='{0}'")]
    [InlineData("param sasTokenValue string? = '{0}'")]
    [InlineData("param sshPrivateKeyData  string  =  '{0}'")]
    public void BicepDefaults(string around)
    {
        Hides(around, "Winter2026!");
        Hides(around, "My Winter; 2026");
    }

    [Theory]
    [InlineData("variable \"db_password\" {\n  type      = string\n  sensitive = true\n  default   = \"{0}\"\n}\n")]
    [InlineData("variable \"api_token\" {\r\n  default = \"{0}\"\r\n}\r\n")]
    [InlineData("variable \"client_secret\" { default = \"{0}\" }")]
    [InlineData("variable \"storage_account_key\" {\n  validation {\n    condition = true\n  }\n  default = \"{0}\"\n}")]
    // Marked as one, whatever it is called, before its default or after.
    [InlineData("variable \"login\" {\n  sensitive = true\n  default = \"{0}\"\n}")]
    [InlineData("  variable \"login\" {\n    default = \"{0}\"\n    sensitive   = true\n  }")]
    [InlineData("TF_VAR_db_password=\"{0}\"")]
    public void TerraformDefaults(string around)
    {
        Hides(around, "Winter2026!");
        Hides(around, "MyGreat77 SecretPhrase");
    }

    [Theory]
    [InlineData("|", "\n")]
    [InlineData(">-", "\n")]
    [InlineData("|2+ # the key", "\r\n")]
    public void KubeconfigBlocks_GoWhole(string scalar, string end)
    {
        const string line = "LS0tLS1CRUdJTiBSU0EgUFJJVkFURSBL";
        var around = "    client-key-data: " + scalar + end + "      {0}" + end + "    username: admin" + end;
        Hides(around, line + end + "      RVktLS0tLQpNSUlFcEFJQkFB" + end + "      QUFB==");
        Hides(around, line);
        Hides(around.Replace("client-key-data", "token"), "abcdefghijklmnopqrstuvwxyz");
    }

    [Theory]
    [InlineData("users:\n- name: robot\n  user:\n    token: {0}\n", "abcdefghijklmnopqr")]
    [InlineData("  user:\r\n    id: me\r\n    token: \"{0}\"\r\n", "abcdefghijklmnopqr")]
    [InlineData("    token: {0}", "abcdefghijklmnopqrstuvwxyzABCDEF")]
    [InlineData("      id-token: {0}\n", "abcdefghijklmnopqrstuvwxyzABCDEF")]
    [InlineData("""{"user":{"token":"{0}"}}""", "abcdefghijklmnopqrstuvwxyzABCDEF")]
    public void TokensOfLettersAlone(string around, string secret) => Hides(around, secret);

    [Theory]
    [InlineData("https://service.invalid/api?password={0}&page=3#results", "Winter2026!")]
    [InlineData("https://service.invalid/api?user=me&password={0}#results", "Winter2026!")]
    [InlineData("https://service.invalid/api?password={0}&page=3", "Winter!Coat")]
    [InlineData("https://service.invalid/api?a=1&amp;password={0}&amp;page=3", "Winter2026!")]
    [InlineData("""{"url":"https://service.invalid/api?a=1\u0026password={0}\u0026page=3"}""", "Winter2026!")]
    [InlineData("https://service.invalid/api?access_token={0}&page=3#results", "abc123def456")]
    [InlineData("https://service.invalid/api?a=1&api_key={0}#results", "abc123def456")]
    [InlineData("https://service.invalid/#access_token={0}&token_type=x", "abc123def456")]
    [InlineData("[here](https://service.invalid/api?password={0})", "Winter2026!")]
    [InlineData("https://service.invalid/api?password={0}&page=3", "Winter)2026)_!")]
    [InlineData("https://service.invalid/api?password={0}", "Winter(2026)_)")]
    [InlineData("https://service.invalid/api?a=1&password={0}#x", "Winter,2026;{a}'b|c")]
    [InlineData("[here](https://service.invalid/api?password={0})", "Winter)_2026")]
    [InlineData("[here](https://service.invalid/api?password={0})", "Winter2026)_!")]
    [InlineData("[here](https://service.invalid/api?password={0}), and on.", "Winter_2026_")]
    [InlineData("(see [here](https://service.invalid/api?password={0})).", "Winter2026!")]
    [InlineData("(see [here](https://service.invalid/api?password={0}) too)", "Winter2026!")]
    [InlineData("(https://service.invalid/api?password={0}).", "Winter2026!")]
    [InlineData("[a](https://service.invalid/api?password={0}),[b](https://service.invalid/)", "Winter2026!")]
    [InlineData("`https://service.invalid/api?password={0}`", "Winter2026!")]
    [InlineData("[here](https://service.invalid/api?token={0})", "abc123)def_456")]
    [InlineData("https://service.invalid/api?api_key={0}&page=3", "abc12345,(6)")]
    // Only an address has parameters: elsewhere these are characters as any.
    [InlineData("DB_PASSWORD={0}", "Winter2026&page=3#x")]
    [InlineData("Server=sql1;Password={0};Database=d", "Winter2026&page=3#x")]
    [InlineData("password: \"{0}\"", "Winter2026&page=3#x")]
    public void AParameterInAnAddress_EndsAtTheNext(string around, string secret) => Hides(around, secret);

    [Theory]
    // Told of a secret, or none given
    [InlineData("param adminPassword string\nparam location string = 'eastus2-region1'")]
    [InlineData("param adminPassword string = newGuid()")]
    [InlineData("param adminPassword string = ''")]
    [InlineData("param keyVaultName string = 'kv-orders-dev-01'")]
    [InlineData("param secretName string = 'orders-secret-01'")]
    [InlineData("param sshPublicKey string = 'ssh-rsa AAAAB3NzaC1yc2E me@pc1'")]
    [InlineData("param signingPublicKeyData string = 'AAAAB3NzaC1yc2E'")]
    [InlineData("param monkey string = 'capuchin-01-Brown!'")]
    [InlineData("param keyPrefix string = 'orders-dev-01'")]
    [InlineData("param tokenizerModel string = 'gpt2-large-01'")]
    [InlineData("param sqlPassword string = '@Microsoft.KeyVault(SecretUri=https://kv1.vault.azure.net/secrets/sql1)'")]
    [InlineData("param sqlPassword string = '${prefix1}-Password'")]
    [InlineData("password: \"@{variables('Password1')}\"")]
    [InlineData("password: \"[parameters('adminPassword1')]\"")]
    [InlineData("Password = @UserPassword")]
    [InlineData("Server=a;Password=@Microsoft.KeyVault(SecretUri=https://kv1.vault.azure.net/secrets/sql1);Database=b")]
    [InlineData("Server=a;Password=;Database=b1 c")]
    [InlineData("Server=a;Password={password1};Database=b")]
    [InlineData("Server=a;Password={config[\"Sql:Password1\"]};Database=b")]
    [InlineData("Server=a;Password={options.Password1 };Database={0};")]
    [InlineData("Server=a;Password={{ .Values.password1 }};Database=b")]
    [InlineData("Server=a;Password=${SQL_PASSWORD1};Database=b")]
    [InlineData("Server=a;Password=${{ secrets.SQL_PASSWORD1 }};Database=b")]
    [InlineData("Server=a;Password=$(SqlPassword1);Database=b")]
    [InlineData("Server=a;Password=$env:SQL_PASSWORD;Database=b")]
    [InlineData("Server=a;Password=%SQL_PASSWORD%;Database=b")]
    [InlineData("Server=a;Password=#{SqlPassword}#;Database=b")]
    [InlineData("Server=a;Password=<the password 1>;Database=b")]
    [InlineData("Server=a;Password=@Microsoft.KeyVault(VaultName=kv1;SecretName=sql1);Database=b")]
    [InlineData("\"Server=a;PWD={\" + password1 + \"};Database=b\"")]
    [InlineData("server = Get(); password = cfg.Get(\"password\"); port = 1;")]
    [InlineData("password = !HasPassword(user);")]
    [InlineData("variable \"ssh_public_key\" {\n  default = \"AAAAB3NzaC1yc2E\"\n}")]
    [InlineData("param tokenUri string = 'https://login1.example.com'")]
    [InlineData("variable \"db_password\" {\n  type = string\n}\n\nvariable \"region\" {\n  default = \"us-east-1-zone\"\n}")]
    [InlineData("variable \"db_password\" {}\nvariable \"region\" {\n  default = \"us-east-1-zone\"\n}")]
    [InlineData("variable \"region\" {\n  default = \"us-east-1-zone\"\n}\nvariable \"login\" {\n  sensitive = true\n}")]
    [InlineData("variable \"secret_name\" {\n  default = \"orders-secret-01\"\n}")]
    [InlineData("variable \"db_password\" {\n  default = var.password1234\n}")]
    [InlineData("client-certificate-data: |\n  LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0t\n")]
    [InlineData("client-key-data: |\n  short\n")]
    [InlineData("Task Run(CancellationToken token);\n    token: cancellationTokenSource\n")]
    [InlineData("password: \"What was the old password?\"")]
    [InlineData("password: \"The password is wrong!\"")]
    [InlineData("print(\"password:\", user1, \"done\")")]
    [InlineData("\"Password='\" + name1 + \"'\"")]
    [InlineData("password: \"\", user: \"someone1234\"")]
    [InlineData("\"Server=a;Password=\" + password1 + \";Database=b\"")]
    [InlineData("\"Server=a;Password='\" + password1 + \"';Database=b\"")]
    [InlineData("\"Server=a;Password=\\\"\" + password1 + \"\\\";Database=b\"")]
    [InlineData("'Server=a;Password=\"' . $password1 . '\";Database=b'")]
    [InlineData("var c = 'Server=a;Password=' + password1 + ';Database=b';")]
    [InlineData("text.Append(\"Server=a;Password=\").Append(password1).Append(\";Database=b\")")]
    [InlineData("print \"Server=a;Password=\" password1 \";Database=b\"")]
    [InlineData("Server=a;Password=\"{password1}\";Database=b")]
    [InlineData("Server=a;Password='${SQL_PASSWORD1}';Database=b")]
    [InlineData("Server=a;Password=\"\";Database=b1234567")]
    [InlineData("var a = \"Server=a;Password=\"; var b1 = \"Database=c\";")]
    [InlineData("https://service.invalid/api?password=&page=1234567890")]
    // C#
    [InlineData("public string Password { get; set; } = string.Empty;")]
    [InlineData("Password = string.Empty")]
    [InlineData("Password = request.Password!, User = request.User!")]
    [InlineData("Password = user!.PasswordHash")]
    [InlineData("var password = Configuration.GetValue(\"Sql:Password\");")]
    [InlineData("AccountKey = configuration[\"Storage:Key\"]")]
    [InlineData("AccountKey = GetStorageAccountKeyFromVault(client);")]
    [InlineData("AccountKey = storageAccount2Settings.PrimaryKey")]
    [InlineData("if (accessKey == someOtherAccessKey2Compare) return;")]
    [InlineData("$\"Server={server};Password={password};\"")]
    [InlineData("new SqlParameter(\"@Password\", password)")]
    [InlineData("CancellationToken token = default;")]
    // Bicep and Terraform
    [InlineData("@secure()\nparam adminPassword string")]
    [InlineData("accountKey: storage.listKeys().keys[0].value")]
    [InlineData("adminPassword: keyVault.getSecret('adminPassword')")]
    [InlineData("connectionString: 'AccountName=${sa.name};AccountKey=${sa.listKeys().keys[0].value}'")]
    [InlineData("client_secret = var.client_secret")]
    [InlineData("TF_VAR_secret_name=orders-secret-01")]
    // PowerShell and shells
    [InlineData("$password = Read-Host -AsSecureString")]
    [InlineData("$env:ARM_CLIENT_SECRET = $secret")]
    [InlineData("export ARM_CLIENT_SECRET=$(az keyvault secret show -n sp)")]
    [InlineData("PWD=/home/me/project1")]
    [InlineData("OLDPWD=/home/me/project1")]
    [InlineData("""PWD=C:\Repos\project1""")]
    [InlineData("curl -H \"Authorization: Bearer $TOKEN\" https://example.com")]
    // YAML
    [InlineData("password: ${{ secrets.SQL_PASSWORD }}")]
    [InlineData("client-certificate-data: LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0tCk1JSUM1")]
    [InlineData("client-key-data: REDACTED")]
    [InlineData("client-key-data: DATA+OMITTED")]
    [InlineData("token: <your-token>")]
    [InlineData("automountServiceAccountToken: false")]
    // Text
    [InlineData("Server=sql1;Password=<your password>;")]
    [InlineData("Server=sql1;Password=yourStrong(!)Password;")]
    [InlineData("https://learn.microsoft.com/azure/storage/common/storage-sas-overview?tabs=azure-cli&view=azs-2024#sig")]
    [InlineData("https://example.com/search?q=password&sp=1&sv=2")]
    [InlineData("A bearer of bad news, and the vault is open.")]
    [InlineData("commit 3391e35b0c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f")]
    public void CodeAndText_Stay(string text) => Stays(text);

    private static void Stays(string text)
    {
        Assert.Equal((text, 0), SecretScanner.Redact(text));
        Assert.Equal(SecretVerdict.Clear, SecretScanner.Look(text));
    }

    [Fact]
    public void WhatWasFoundBefore_StillIs()
    {
        Hides("use {0} now", "ghp_" + "0123456789abcdefghijABCDEFGHIJ012345");
        Hides("OPENAI={0}", "sk-proj-" + "abcdefghijklmnopqrstuvwxyz0123456789");
        Hides("\"password\": \"{0}\"", "hunter2hunter2");
        Hides("api_key: {0}", "abc123def456");
        Hides("id {0}.", "ASIA" + "IOSFODNN7EXAMPLE");
        Hides("Authorization: Bearer {0}", "abc123def456ghi789");
    }

    [Fact]
    public void Redact_CountsEach_AndTheSecondTimeFindsNone()
    {
        var (text, count) = SecretScanner.Redact($"AccountKey={AzureKey};\nVAULT_TOKEN={"hvs." + VaultBody}\r\npassword=hunter2hunter2 # héllo 🔑\n");
        Assert.Equal(($"AccountKey={Mark};\nVAULT_TOKEN={Mark}\r\npassword={Mark} # héllo 🔑\n", 3), (text, count));
        Assert.Equal((text, 0), SecretScanner.Redact(text));
        Assert.Equal(("", 0), SecretScanner.Redact(""));
        Assert.Throws<ArgumentNullException>(() => SecretScanner.Redact(null!));
    }

    [Fact]
    public void OutOfTime_IsUnread_AndHiddenWhole()
    {
        Assert.Equal(SecretVerdict.Unread, SecretScanner.Look("text", _ => throw new RegexMatchTimeoutException()));
        Assert.Equal((Mark, 1), SecretScanner.Hide("text", _ => throw new RegexMatchTimeoutException()));
    }

    /// <summary>Four times as much takes about four times as long, not sixteen: what is read here has no pattern's limit of time over it.</summary>
    [Fact]
    public void ValuesAreRead_InStepWithTheirLength()
    {
        var run = new string('\\', 100_000);
        Assert.Equal(run.Length, SecretScanner.EndInAddress(run, 0));
        Within(50, "an address", () => SecretScanner.EndInAddress(run + "x", 0));
        Within(50, "a connection string", () => SecretScanner.EndInConnection(run + "x", 0, run.Length + 1));
        Within(50, "quotes", () => SecretScanner.EndOfQuoted(run + "x", 0, '"', 0));
        // It ends where it did: before the quote with the backslashes that go with it, and before the next parameter.
        Assert.Equal(1, SecretScanner.EndInAddress("a\\\\\\\" b", 0));
        Assert.Equal(3, SecretScanner.EndInAddress("a\\\\\\u0026b=1", 0));
        Assert.Equal(5, SecretScanner.EndInAddress("a\\\\\\b", 0));
        Within(1000, "all of it", () => SecretScanner.Redact("https://a.b/c?password=" + run));
        Within(1000, "nested parameters", () => SecretScanner.Redact(string.Concat(Enumerable.Repeat("?password=", 10_000))));
    }

    /// <summary>
    /// One line of a password's name again and again, in a connection string whose every semicolon is a character's in XML: no value is a password, and each goes to the line's end. Eight times as
    /// much takes about eight times the work, not sixty-four.
    /// </summary>
    [Theory]
    [InlineData("Server=a&lt;pwd=", "")]
    [InlineData("Server=a&lt;pwd=", "    ")]
    [InlineData("server=a&lt;pwd=a b ", "")]
    [InlineData("Server=a&lt;pwd=$(", "")]
    [InlineData("Server=a&lt;pwd=$()", "")]
    [InlineData("Server=a&lt;pwd={{}}", "")]
    [InlineData("Driver=a&lt;pwd={", "")]
    public void ValuesThatEndTogether_AreReadInStepWithTheLine(string part, string end)
    {
        string Line(int length) => string.Concat(Enumerable.Repeat(part, length / part.Length)) + string.Concat(Enumerable.Repeat(end, length / part.Length));
        var (shorter, longer) = (Line(8_000), Line(64_000));
        Assert.Equal((shorter, 0), SecretScanner.Redact(shorter));
        // Work and not time: what other tests take of the processor meanwhile does not count. The least of a few, as the first may have code compiled.
        var least = Enumerable.Range(0, 3).Min(_ => Work(shorter));
        var most = ulong.MaxValue;
        for (var tries = 0; tries < 3 && most / least >= 24; tries++) most = Math.Min(most, Work(longer));
        Assert.True(most / least < 24, (double)most / least + " times the work");

        static ulong Work(string text)
        {
            Assert.True(QueryThreadCycleTime(GetCurrentThread(), out var before));
            SecretScanner.Redact(text);
            Assert.True(QueryThreadCycleTime(GetCurrentThread(), out var after));
            return after - before;
        }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    /// <summary>A password behind a value on the same line that is none, and that goes as far as it does, is told by itself: what the longer one is not strong by, or is a reference by, is not its own.</summary>
    [Theory]
    // No digit before it, and one behind.
    [InlineData("Server=a&lt;pwd=&lt;Server=b;pwd={0};Encrypt=true", "hunter2hunter2")]
    // More than one capital is asked for only with spaces.
    [InlineData("server=a&lt;pwd=some words server=b&lt;pwd={0}", "Longpassword!")]
    // Base64 alone.
    [InlineData("server=a&lt;pwd=words&lt;pwd={0}", "abcdefghijklmnop==")]
    // References: a word for one to be given, a template's, a shell's and an expression.
    [InlineData("Server=a&lt;pwd=your-own&lt;pwd={0}", "hunter2hunter2")]
    [InlineData("Server=a&lt;pwd={{a&lt;pwd={0}", "hunter2hunter2}}")]
    [InlineData("Server=a&lt;pwd=$(a&lt;pwd={0}", "hunter2hunter2)")]
    [InlineData("Server=a&lt;pwd=@Microsoft.KeyVault(a&lt;pwd={0}", "hunter2hunter2")]
    public void APassword_BehindAValueThatIsNone_IsFound(string around, string secret)
    {
        Hides(around, secret);
        // However much is passed over before it, and with more behind it.
        var names = string.Concat(Enumerable.Repeat("Server=a&lt;pwd=", 1000));
        Hides((names + "&lt;port=1;" + around + ";" + names).Replace("port=1", "port=x", StringComparison.Ordinal), secret);
    }

    /// <summary>The same in ODBC's braces, which are its own, whether their end is near or farther than is looked for it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2000)]
    public void APasswordInBraces_BehindAValueThatIsNone_IsFound(int longer) => Hides("driver=a&lt;pwd=some words&lt;pwd={0}", "{Longpassword!" + new string('x', longer) + "}");

    /// <summary>A password goes to its end, however far that is.</summary>
    [Theory]
    [InlineData("Server=a;pwd={0};Encrypt=true")]
    [InlineData("Server=a&lt;pwd=&lt;Server=b;pwd={0}   ")]
    public void ALongPassword_IsHiddenToItsEnd(string around) => Hides(around, "aB1" + new string('x', 100_000) + "&amp;pass word&lt;" + new string('y', 100_000) + "Z");

    /// <summary>Text made to be looked through slowly: names without values, values without ends, and half of what is looked for.</summary>
    [Theory]
    [InlineData("a-b_c-")]
    [InlineData("password=")]
    [InlineData("password=a")]
    [InlineData("password = ")]
    [InlineData("password=\"aB")]
    [InlineData("password=\"aaaaaaaaa ")]
    [InlineData("password='aaaa''''")]
    [InlineData("password=\"a\\\"")]
    [InlineData("\\\"token\\\": \\\"a1 ")]
    [InlineData("?password=a&")]
    [InlineData("?password=")]
    [InlineData(";pwd={")]
    [InlineData("Server=a;pwd={")]
    [InlineData("Server=a;pwd={}}")]
    [InlineData("Server=a;pwd=a&amp;")]
    [InlineData("Server=;")]
    [InlineData("param secretkeytoken")]
    [InlineData("variable \"secret\" {\n")]
    [InlineData("variable \"a\" {\n sensitive\n default = \"a\n")]
    [InlineData("client-key-data: |\n aaaaaaaaaaaaaaaaaaaaa\n")]
    [InlineData("token: aaaaaaaaaaaaaaaaaa\n")]
    [InlineData("user:\n token: aaaaaaaaaaaaaaaaaa.\n")]
    [InlineData(";pwd=aB")]
    [InlineData("pwd=\"")]
    [InlineData("pwd=\"\"")]
    [InlineData("pwd=\"\"\"")]
    [InlineData("pwd=\"\"\"\"\"\" ")]
    [InlineData("server=a;pwd=\"; ")]
    [InlineData("server=a;pwd='\"\"pwd=\"''")]
    [InlineData("pwd=\\\"\\\\")]
    [InlineData("server=;pwd=\" + + ")]
    [InlineData("server=a;pwd=\"+aB+\";")]
    [InlineData("AccountKey=")]
    [InlineData("accesskeyABCDEFGH")]
    [InlineData("TF_VAR_")]
    [InlineData("TF_VAR_secret_")]
    [InlineData("sig=aaaaaaaaaaaaaaaaaaaaaaaaa&")]
    [InlineData("sv=sig=")]
    [InlineData("vault s.")]
    [InlineData("vault s.abcdefghijklmnopqrstuvwx ")]
    [InlineData("Bearer aaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aws_secret_access_key ")]
    [InlineData("hvs.")]
    [InlineData("authorization")]
    [InlineData("Authorization: Basic ")]
    [InlineData("Authorization: Basic aaaaaaaaaaaa")]
    [InlineData("Authorization: Basic aaaaaaaaaaaa ")]
    [InlineData("Authorization\\\\\\\\\" ")]
    [InlineData("**Authorization:** ")]
    [InlineData("*_`~authorization*_`~\"*_`~:*_`~ *_`~")]
    [InlineData("\"Authorization\":\n  ")]
    [InlineData("\"Authorization\"\n\n:\n\n[\n\n")]
    [InlineData("\"Authorization\":[\"Basic ")]
    [InlineData("Authorization: Basic \\\n")]
    [InlineData("Authorization: Basic aaaa\\u002B\\/\\u003D")]
    [InlineData("**Authorization: Basic** ")]
    [InlineData("Authorization: Basic*_`~ *_`~")]
    [InlineData("Authorization: Basic ~~Optional~~ ")]
    [InlineData("Authorization, Basic Opt ")]
    [InlineData("Authorization: Basic aaaa\\\\\\\\\\\\\\\\")]
    [InlineData("-----BEGIN PGP PRIVATE ")]
    [InlineData("-----BEGIN PGP PUBLIC KEY BLOCK-----\n")]
    [InlineData("-----END PGP PRIVATE KEY BLOCK")]
    [InlineData("A")]
    [InlineData(" ")]
    public void ALongText_IsLookedThroughAtOnce(string part)
    {
        var text = string.Concat(Enumerable.Repeat(part, 20_000 / part.Length));
        // Redact goes through every one of them, not only up to the first found.
        Within(1000, part, () => { Assert.NotEqual(SecretVerdict.Unread, SecretScanner.Look(text)); Assert.NotEqual((Mark, 1), SecretScanner.Redact(text)); });
    }

    /// <summary>The same for what stands once, with one long run behind it that the value may be looked for behind.</summary>
    [Theory]
    [InlineData("\"Authorization\"", "\n")]
    [InlineData("\"Authorization\":", "\n")]
    [InlineData("\"Authorization\":[", " \n")]
    [InlineData("Authorization: Basic", " ")]
    [InlineData("Authorization: Basic \\\n", " ")]
    [InlineData("Authorization: Basic ", "a\\/")]
    [InlineData("Authorization: Basic a", "\\")]
    [InlineData("Authorization: Basic", "*")]
    [InlineData("Authorization: Basic ", "`")]
    [InlineData("Authorization: Basic ", "~_")]
    [InlineData("Authorization: Basic Optional", "_")]
    [InlineData("Authorization: Basic ", "Open")]
    [InlineData("Authorization: Basic OPT", "IONAL")]
    [InlineData("Authorization: Basic ", "Open-")]
    public void ALongRunBehindAHeadersName_IsLookedThroughAtOnce(string before, string part)
    {
        var text = before + string.Concat(Enumerable.Repeat(part, 200_000 / part.Length)) + "!";
        Within(1000, before, () => Assert.Equal((text, 0), SecretScanner.Redact(text)));
    }

    /// <summary>
    /// Whether it is ever done in time, in a few tries: with the other tests running a single one may wait for a processor longer than it works, while what
    /// takes too long by itself does so every time.
    /// </summary>
    private static void Within(int milliseconds, string what, Action look)
    {
        var least = TimeSpan.MaxValue;
        for (var tries = 0; tries < 5 && least.TotalMilliseconds >= milliseconds; tries++)
        {
            var took = Stopwatch.StartNew();
            look();
            if (took.Elapsed < least) least = took.Elapsed;
        }
        Assert.True(least.TotalMilliseconds < milliseconds, least + ": " + what);
    }

    /// <summary>A token within a password is a value of its own. Hidden first, it would leave the rest of the password with nothing to tell it by.</summary>
    [Fact]
    public void ValuesThatShareCharacters_AreHiddenWhole()
    {
        var token = "ghp_" + new string('a', 18) + "B1c2D3e4F5g6H7i8J9";
        Assert.Equal(("password=\"" + Mark + "\" then " + Mark, 2), SecretScanner.Redact("password=\"abc def " + token + " and more\" then " + token));
    }

    // Made up, with the marks Azure puts in its own.
    private const string EntraSecret = "abC8Q" + "~dEfGhIjKlMnOpQrStUvWxYz0123456789_";
    private static readonly string StorageKey = string.Concat(Enumerable.Repeat("aB3dE5fG7h", 8))[..76] + "+ASt" + "aB3dEQ==";
    private static readonly string BusKey = string.Concat(Enumerable.Repeat("aB3dE5fG7h", 4))[..33] + "+ASb" + "aB3dEQ=";

    /// <summary>Those that are told by their own form, with no name beside them.</summary>
    [Theory]
    [InlineData("The secret for the app is {0}, and it ends in June.")]
    [InlineData("""{ "keyName": "key1", "permissions": "FULL", "value": "{0}" }""")]
    [InlineData("| key1 | {0} |")]
    [InlineData("$key = '{0}'")]
    [InlineData("az login --service-principal -u 11111111-2222-3333-4444-555555555555 -p {0} --tenant contoso")]
    public void KeysOfAzuresOwnForm_WithNoNameBesideThem(string around)
    {
        foreach (var secret in new[] { EntraSecret, StorageKey, BusKey }) Hides(around, secret);
    }

    [Theory]
    [InlineData("Server=tcp:sql1.database.windows.net,1433;Initial Catalog=db1;User ID=admin1;Password={0};Encrypt=True;", "Winter2026!x")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKCAQEA\n-----END RSA PRIVATE KEY-----", "")]
    [InlineData("token {0} given", "eyJhbGciOiJSUzI1NiJ9" + ".eyJzdWIiOiIxMjM0NTY3ODkwIn0" + ".c2lnbmF0dXJlLW9mLW5vYm9keQ")]
    public void AnAdministratorsSecrets_AreNotInWhatIsKept(string around, string secret)
    {
        var text = around.Replace("{0}", secret, StringComparison.Ordinal);
        var (verdict, clean) = RedactedCopy.LookAtMarkdown(text);
        Assert.Equal((SecretVerdict.Found, 1), (verdict, clean.Count));
        Assert.DoesNotContain(secret.Length > 0 ? secret : "MIIEpAIBAAKCAQEA", clean.Text, StringComparison.Ordinal);
        Assert.Contains(Mark, clean.Text, StringComparison.Ordinal);
    }

    /// <summary>A name and a password as a header has them. Made here, so that none stands in this file.</summary>
    private static string Basic(string credentials) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(credentials));

    [Theory]
    [InlineData("Authorization: Basic {0}")]
    [InlineData("> authorization: basic {0}\r\n> Accept: */*")]
    [InlineData("Proxy-Authorization:  Basic\t{0}")]
    [InlineData("curl -H \"Authorization: Basic {0}\" https://example.com")]
    [InlineData("curl -H 'Authorization: Basic {0}' https://example.com")]
    [InlineData("{\"Authorization\":\"Basic {0}\"}")]
    [InlineData("{\\\"Authorization\\\": \\\"Basic {0}\\\"}")]
    [InlineData("$headers = @{ Authorization = \"Basic {0}\" }")]
    [InlineData("headers[\"Authorization\"] = \"Basic {0}\"")]
    [InlineData("client.headers.add('Authorization', 'Basic {0}')")]
    [InlineData("'Authorization' => 'Basic {0}'")]
    [InlineData("It sends Authorization: Basic {0}.")]
    [InlineData("Authorization: Basic {0}... and so on")]
    // Markdown's marks, in text that is looked through as it is written.
    [InlineData("**Authorization:** Basic {0}")]
    [InlineData("**Authorization**: Basic {0}")]
    [InlineData("- __Authorization:__ Basic {0}")]
    [InlineData("*Authorization*: Basic {0}")]
    [InlineData("~~Authorization:~~ Basic {0}")]
    [InlineData("`Authorization`: Basic {0}")]
    [InlineData("`Authorization:` Basic {0}")]
    [InlineData("`Authorization`: `Basic {0}`")]
    [InlineData("**`Authorization`:** `Basic {0}`")]
    [InlineData("`\"Authorization\"`: `\"Basic {0}\"`")]
    [InlineData("**Authorization: Basic** {0}")]
    [InlineData("__Authorization: Basic__ {0}")]
    [InlineData("`Authorization: Basic` {0}")]
    [InlineData("~~Authorization: Basic~~ {0}")]
    [InlineData("Authorization: **Basic** {0}")]
    [InlineData("Authorization: Basic **{0}**")]
    [InlineData("Authorization: Basic *{0}*")]
    [InlineData("Authorization: Basic __{0}__")]
    [InlineData("Authorization: Basic _{0}_")]
    [InlineData("Authorization: Basic `{0}`")]
    [InlineData("Authorization: Basic ~~{0}~~")]
    [InlineData("Authorization: Basic **`{0}`**")]
    [InlineData("Authorization: Basic **~~{0}~~**")]
    [InlineData("Authorization: Basic ~~**{0}**~~")]
    [InlineData("**Authorization:** `Basic` `{0}`")]
    [InlineData("**Authorization: Basic** `{0}`")]
    // A heading or a word before it, and the header itself behind that.
    [InlineData("**Authorization: Basic** `Authorization: Basic {0}`")]
    [InlineData("**Authorization: Basic** Authorization: Basic {0}")]
    // A comma sets it in a call, and in a table without quotes.
    [InlineData("client.headers.add(HeaderNames.Authorization, 'Basic {0}')")]
    [InlineData("Authorization,Basic {0}")]
    [InlineData("For authorization, Basic {0} is sent.")]
    // JSON with the value on a line of its own, or in a list.
    [InlineData("{\"Authorization\":\n  \"Basic {0}\"}")]
    [InlineData("{\"Authorization\"\r\n  :\r\n  \"Basic {0}\"\r\n}")]
    [InlineData("{\"Authorization\":[\"Basic {0}\"]}")]
    [InlineData("{\n  \"Authorization\": [\n    \"Basic {0}\"\n  ]\n}")]
    [InlineData("{\\\"Authorization\\\":[\\\"Basic {0}\\\"]}")]
    // A shell's line that goes on: Bash's, PowerShell's and cmd's.
    [InlineData("curl -H \"Authorization: Basic \\\n{0}\" https://example.com")]
    [InlineData("curl -H \"Authorization: Basic `\r\n  {0}\" https://example.com")]
    [InlineData("curl -H \"Authorization: Basic^\r\n {0}\" https://example.com")]
    public void BasicCredentials(string around)
    {
        // Of letters alone, with and without padding, with a digit, with marks, short, and long.
        foreach (var credentials in new[] { "demo:some words", "demo:madeup", "demo:madeup77", "démo:mädé-up?>~", "a:b", ":madeup", "demo:" + new string('x', 5000) }) Hides(around, Basic(credentials));
        // Written for an address, and without its padding.
        Hides(around, Basic("démo:mädé-up?>~").Replace('+', '-').Replace('/', '_').TrimEnd('='));
        // No name and password, but a service's own key.
        Hides(around, "0a1b2c3d-" + "made-up-4e5f");
        Hides(around, "madeup." + "a1b2c3d4." + "e5f6");
    }

    /// <summary>JSON may write a plus, a slash and an equals sign as an escape, and has more backslashes before it within other JSON.</summary>
    [Theory]
    [InlineData("\\u002B", "\\u002F", "\\u003D")]
    [InlineData("\\u002b", "\\u002f", "\\u003d")]
    [InlineData("\\\\u002B", "\\\\u002F", "\\\\u003D")]
    [InlineData("+", "\\/", "=")]
    [InlineData("\\u002B", "/", "=")]
    public void BasicCredentials_WithEscapes(string plus, string slash, string equals)
    {
        string Escaped(string value) => value.Replace("+", plus, StringComparison.Ordinal).Replace("/", slash, StringComparison.Ordinal).Replace("=", equals, StringComparison.Ordinal);
        // With a plus and two at the end, with a slash before the colon, and a service's own key with both.
        var (pluses, slashes, key) = (Basic("ab>:madeup"), Basic("ab?:madeup1"), "madeup+" + "made/up+" + "4e5f==");
        Assert.True(pluses.Contains('+') && pluses.EndsWith("==", StringComparison.Ordinal) && slashes.Contains('/'));
        foreach (var value in new[] { pluses, slashes, key })
        {
            Hides("{\"Authorization\":\"Basic {0}\",\"Accept\":\"text\\u002Fhtml\"}", Escaped(value));
            Hides("{\\\"Authorization\\\":\\\"Basic {0}\\\",\\\"Accept\\\":\\\"*\\\"}", Escaped(value));
            Hides("\"Authorization: Basic {0}\\nAccept: text\\/html\"", Escaped(value));
        }
    }

    /// <summary>Cut off anywhere, no part of the password is left.</summary>
    [Fact]
    public void BasicCredentials_CutOff_AreHiddenOnceAnyOfThePasswordIsThere()
    {
        var whole = Basic("demo:madeup-password");
        // Six characters hold the name and four bits of the colon, seven the colon as well, and the password begins after it.
        for (var length = 7; length <= whole.Length; length++) Hides("Authorization: Basic {0}", whole[..length]);
    }

    [Theory]
    [InlineData("Authorization: Basic")]
    [InlineData("Authorization: Basic authentication is off for this tenant.")]
    [InlineData("Authorization: Basic Authentication, RFC 7617")]
    [InlineData("Authorization: Basic or Bearer")]
    [InlineData("Authorization: Basic <credentials>")]
    [InlineData("Authorization: Basic YOUR_BASE64_CREDENTIALS_1")]
    [InlineData("Authorization: Basic base64-encoded-credentials")]
    [InlineData("Authorization: Basic base64(user:password)")]
    [InlineData("Authorization: Basic toBase64(user)")]
    [InlineData("curl -H \"Authorization: Basic $CREDENTIALS_1\" https://example.com")]
    [InlineData("curl -H \"Authorization: Basic $(printf %s \"$USER1:$PASS1\" | base64)\" https://example.com")]
    [InlineData("headers[\"Authorization\"] = \"Basic \" + encoded1;")]
    [InlineData("WWW-Authenticate: Basic realm=\"site1\"")]
    [InlineData("**Authorization:** Basic authentication is off for this tenant.")]
    [InlineData("**Authorization**: `Basic <credentials>`")]
    [InlineData("{\"Authorization\":\n  \"Basic authentication\"}")]
    [InlineData("{\"Authorization\":[\"Basic <credentials>\",\"Bearer <token>\"]}")]
    // The digits are an escape's.
    [InlineData("{\"Authorization\":\"Basic credentials\\u002Fpassword\"}")]
    [InlineData("curl -H \"Authorization: Basic \\\n$CREDENTIALS_1\" https://example.com")]
    // A heading, and what is said below it.
    [InlineData("Authorization:\n\nBasic tier2026-plan has none.")]
    [InlineData("Basic tier, Basic 12345678, and a Basic B1 plan for 2026")]
    [InlineData("Visual Basic 6.0 and BASIC-80 programs; the authorization: basic rules")]
    // Words that read as Base64 have a colon in them.
    [InlineData("Authorization: Basic Only")]
    [InlineData("Authorization: Basic Or Bearer")]
    [InlineData("Authorization: Basic Over TLS")]
    [InlineData("Authorization: Basic Optional")]
    [InlineData("Authorization: Basic Okta")]
    [InlineData("Authorization: Basic OpenID")]
    [InlineData("Authorization: Basic Optional.")]
    [InlineData("**Authorization: Basic** Only for the old clients")]
    [InlineData("**Authorization:** Basic **Only**")]
    [InlineData("Authorization: Basic ~~Optional~~")]
    [InlineData("Authorization: Basic __Optional__")]
    // So have code and what stands for a credential.
    [InlineData("headers.Authorization = Basic Open(creds)")]
    [InlineData("Authorization: Basic Options[0]")]
    [InlineData("Authorization: Basic Options.Auth")]
    [InlineData("Authorization: Basic dummyToken")]
    [InlineData("Authorization: Basic your_Token")]
    [InlineData("Authorization: Basic dummyToken1")]
    // A sentence's comma sets nothing.
    [InlineData("For authorization, Basic RFC-7617 uses UTF-8.")]
    [InlineData("For **authorization**, Basic tier2026-plan has none.")]
    public void TheWordBasic_Stays(string text)
    {
        Stays(text);
        Assert.Equal((SecretVerdict.Clear, new Redacted(text, 0)), RedactedCopy.LookAtMarkdown(text));
    }

    /// <summary>Words of any kind a text may have behind the header's, as a sentence, a heading and code write them.</summary>
    private const string Ordinary = """
        a about above access account action active add admin after all allow alone also always an and any api app are as at auth authentication authorization available azure base64 basic be bearer because before below between both bug but by
        call can case certificate challenge change check clear client code config configuration connection cookie credential credentials data default deprecated details digest directory disabled does domain each enabled encoding endpoint
        error even every example expected failed fails first flow for from gateway get has header headers here host how http if in instead into is it its job just kerberos key later less like list login major many may method mode more most must
        name negotiate never new no nonce none not note now number object of off often ok okay old on once one ongoing only onto open opaque opens operation operations operator opt optional optionally options or oracle order ordinary organization
        origin original other others otherwise ought our ours out outer output outside over overall overflow override overview own owner page password plain plus policy port prior protocol proxy public question rather read realm refresh remote
        request required response retry rules same scheme scope secret security see sends server service session set should sign since site so some standard still stop string such support supported switch tenant than that the then there these this
        tier to token tokens top type until up url use used user username uses value version very via was we web what when where which while who why will with without word works would yes you your zone adjoining benzol conjoin
        Okta Oslo Ohio Olive Oxford Outlook Opera OpenID OpenIdConnect OpenAPI OpenSSL OpenVPN OpenSearch OneDrive OnPrem OptIn CloudTopic authToken accessToken
        dummyToken clientToken firstOption adminOptions userOptions isOptional Options.Auth Options.Value Only.Basic your_Token my_Option on-premises on-prem Opt-in Or/And On/Off Open/Closed Over-the-wire open_id
        """;

    /// <summary>As written, with a capital and in capitals.</summary>
    [Fact]
    public void OrdinaryWords_AreNoBasicCredentials()
    {
        foreach (var word in Ordinary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            foreach (var written in new[] { word, char.ToUpperInvariant(word[0]) + word[1..], word.ToUpperInvariant() })
                foreach (var around in new[] { "Authorization: Basic {0}", "Authorization: Basic {0}, and more", "Authorization: Basic {0}(creds)", "Authorization: Basic {0}[0]", "**Authorization: Basic** {0}", "Authorization: Basic **{0}**" })
                    Stays(around.Replace("{0}", written, StringComparison.Ordinal));
    }

    /// <summary>
    /// Names and passwords of every length, also with no name, as a service's token has it, and with letters outside ASCII in UTF-8 and in the encodings of one byte: none is taken for a word, whole or
    /// cut off. Up to two characters of a password without a name may be: that Base64 is a word's as well (<c>Only</c>).
    /// </summary>
    [Theory]
    [InlineData("", "utf-8")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ", "utf-8")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", "utf-8")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 !\"#$%&'()*+,-./:;<=>?@[]^_`{|}~", "utf-8")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789äöüßéèñçøåÄÖÜłžшдλ漢字€", "utf-8")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789äöüßéèñçøåÄÖÜ", "iso-8859-1")]
    // As bytes: the euro sign and Š, Ž, š and ž in Windows' encodings, and ü, é, â, ä, ö, Ä, Ö and Ü in a console's.
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789\u0080\u008a\u008e\u009a\u009e\u00e8\u00fc", "iso-8859-1")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789\u0081\u0082\u0083\u0084\u0094\u008e\u0099\u009a", "iso-8859-1")]
    public void MadeUpNamesAndPasswords_AreNoWords(string beside, string encoding)
    {
        var (characters, bytes, random) = ("abcdefghijklmnopqrstuvwxyz" + beside, System.Text.Encoding.GetEncoding(encoding), new Random(7617));
        string Of(int length) => string.Concat(Enumerable.Range(0, length).Select(_ => characters[random.Next(characters.Length)]));
        for (var i = 0; i < 6000; i++)
        {
            var name = i % 4 == 0 ? "" : Of(random.Next(1, 20)).Replace(':', '.');
            var whole = Convert.ToBase64String(bytes.GetBytes(name + ":" + Of(random.Next(3, 60))));
            var inAddress = whole.Replace('+', '-').Replace('/', '_').TrimEnd('=');
            // With three bytes of the password.
            var least = (bytes.GetByteCount(name) + 1 + 3) * 4 / 3 + 1;
            foreach (var value in new[] { whole, inAddress, inAddress[..random.Next(Math.Min(least, inAddress.Length), inAddress.Length + 1)] })
                Assert.Equal("Authorization: Basic " + Mark, SecretScanner.Redact("Authorization: Basic " + value).Text);
        }
    }

    // Of parts and with no key in it, so that no scan of this repository takes it for one.
    private const string PgpBegin = "-----BEGIN PGP PRIVATE " + "KEY BLOCK-----", PgpEnd = "-----END PGP PRIVATE " + "KEY BLOCK-----";
    private const string PgpBody = "Version: Made Up 1\n\nbWFkZXVwbWFkZXVw\nbm90YWtleQ==\n=aB3d\n";

    [Fact]
    public void PgpPrivateKeyBlocks()
    {
        foreach (var line in new[] { "\n", "\r\n", "\\n", " " })
        {
            var block = (PgpBegin + "\n" + PgpBody + PgpEnd).Replace("\n", line, StringComparison.Ordinal);
            Hides("gpg --armor --export-secret-keys\n{0}\nand more", block);
        }
        // Each ends with its own end, and what is between two stays.
        var whole = PgpBegin + "\n" + PgpBody + PgpEnd;
        Assert.Equal((Mark + "\nbetween\n" + Mark, 2), SecretScanner.Redact(whole + "\nbetween\n" + whole));
    }

    /// <summary>One that is cut off goes to the text's end, wherever the cut is.</summary>
    [Fact]
    public void APgpPrivateKeyBlock_CutOff_GoesToTheEnd()
    {
        var whole = PgpBegin + "\n" + PgpBody + PgpEnd;
        for (var length = PgpBegin.Length; length <= whole.Length; length++) Assert.Equal(("key:\n" + Mark, 1), SecretScanner.Redact("key:\n" + whole[..length]));
    }

    private const string PemBegin = "-----BEGIN RSA PRIVATE " + "KEY-----", PemEnd = "-----END RSA PRIVATE " + "KEY-----";

    /// <summary>Another kind's lines, as a comment in it may have, neither end a block nor take what is hidden after them.</summary>
    [Fact]
    public void APrivateKeyBlock_EndsOnlyWithItsOwnKindsEnd()
    {
        Hides("a\n{0}\nb", PgpBegin + "\nComment: " + PemEnd + "\n\n" + PgpBody + PgpEnd);
        Hides("a\n{0}\nb", PgpBegin + "\nComment: -----END PRIVATE " + "KEY-----\n\n" + PgpBody + PgpEnd);
        Hides("a\n{0}\nb", PemBegin + "\nComment: " + PgpEnd + "\n\nbWFkZXVw\n" + PemEnd);
        // In every order of up to six of the lines, a word shows only where no block of either kind is open.
        string[] lines = [PemBegin, PemEnd, PgpBegin, PgpEnd];
        for (var length = 1; length <= 6; length++)
            for (var order = 0; order < 1 << 2 * length; order++)
            {
                var (text, shown) = (new System.Text.StringBuilder("w0w\n"), new List<string> { "w0w" });
                var (pem, pgp) = (false, false);
                for (var at = 0; at < length; at++)
                {
                    var line = order >> 2 * at & 3;
                    if (line < 2) pem = line == 0; else pgp = line == 2;
                    text.Append(lines[line]).Append("\nw").Append(at + 1).Append("w\n");
                    if (!pem && !pgp) shown.Add("w" + (at + 1) + "w");
                }
                Assert.Equal(shown, Regex.Matches(SecretScanner.Redact(text.ToString()).Text, "w[0-9]w").Select(word => word.Value));
            }
    }

    [Theory]
    [InlineData("-----BEGIN PGP PUBLIC KEY BLOCK-----\n\nbWFkZXVw\n=aB3d\n-----END PGP PUBLIC KEY BLOCK-----")]
    [InlineData("-----BEGIN PGP MESSAGE-----\n\nbWFkZXVw\n=aB3d\n-----END PGP MESSAGE-----")]
    [InlineData("-----BEGIN PGP SIGNATURE-----\n\nbWFkZXVw\n=aB3d\n-----END PGP SIGNATURE-----")]
    [InlineData("The armor says PGP PRIVATE KEY BLOCK in its first line.")]
    public void OtherPgpBlocks_Stay(string text) => Stays(text);

    /// <summary>Both are gone from what is kept of a message and of a copied reply, and from a second opinion's packet.</summary>
    [Fact]
    public void BasicCredentialsAndPgpBlocks_AreNotInWhatIsKept()
    {
        var secret = Basic("demo:madeup-password");
        foreach (var (text, gone) in new[] { ("Run:\n\n```\ncurl -H \"Authorization: Basic " + secret + "\" https://example.com\n```\n", secret), ("**Authorization:** Basic " + secret, secret),
            ("**Authorization: Basic** " + secret, secret), ("Authorization: Basic **" + secret + "**", secret), ("`Authorization: Basic` " + secret, secret), ("Authorization: Basic `" + secret + "`", secret),
            ("~~Authorization: Basic~~ " + secret, secret), ("Authorization: Basic ~~" + secret + "~~", secret), ("The key:\n\n" + PgpBegin + "\n" + PgpBody + PgpEnd + "\n\nDone.", "bWFkZXVw") })
        {
            Assert.Equal(SecretVerdict.Found, CleanCopy.Look(text));
            var (verdict, clean) = RedactedCopy.LookAtMarkdown(text);
            Assert.Equal((SecretVerdict.Found, 1), (verdict, clean.Count));
            Assert.DoesNotContain(gone, clean.Text, StringComparison.Ordinal);
            Assert.Contains(Mark, clean.Text, StringComparison.Ordinal);
            // As the question, as a message of either side, as the first request and as what was selected.
            var nothing = new ConsultSnapshot("Claude Code", @"C:\work\app", []);
            foreach (var packet in new[]
            {
                ConsultPacket.Create(nothing, text), ConsultPacket.Create(nothing with { Messages = [new("user", text, null, null)] }, null), ConsultPacket.Create(nothing with { Messages = [new("assistant", text, null, null)] }, null),
                ConsultPacket.Create(nothing with { Messages = [new("user", "Go on", null, null)], First = text }, null), ConsultPacket.Create(nothing with { Selection = text }, null)
            })
            {
                Assert.Equal(1, packet.Hidden);
                Assert.DoesNotContain(gone, packet.Body, StringComparison.Ordinal);
                Assert.Contains(Mark, packet.Body, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>What an Azure administrator's sessions are full of, and nobody's secret.</summary>
    [Theory]
    [InlineData("tenantId: 72f988bf-86f1-41af-91ab-2d7cd011db47, appId 11111111-2222-3333-4444-555555555555")]
    [InlineData("""{ "clientId": "11111111-2222-3333-4444-555555555555", "objectId": "99999999-8888-7777-6666-555555555555" }""")]
    [InlineData("secretId = 11111111-2222-3333-4444-555555555555")]
    [InlineData("/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-prod-01/providers/Microsoft.Storage/storageAccounts/stprod01")]
    [InlineData("/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-1/providers/Microsoft.KeyVault/vaults/kv-prod-01/secrets/sql-password-01")]
    [InlineData("https://kv-prod-01.vault.azure.net/secrets/sql-password/0123456789abcdef0123456789abcdef")]
    [InlineData("d10463e2 Raise the limits\n1a9698834f5d6e7c8b9a0f1e2d3c4b5a69788796 Let a lead say")]
    [InlineData("sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08")]
    [InlineData("\"integrity\": \"sha512-9S1xT3aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5bC7dE9fG1hJ3kL5mN7pQ9rS1tU3vW5xY7zA9bC1dE3fG==\"")]
    [InlineData("$keys = Get-AzStorageAccountKey -ResourceGroupName rg-prod-01 -Name stprod01\n$ctx = New-AzStorageContext -StorageAccountName stprod01 -StorageAccountKey $keys[0].Value")]
    [InlineData("$secret = Get-AzKeyVaultSecret -VaultName kv-prod-01 -Name sql-admin-01 -AsPlainText")]
    [InlineData("$password = ConvertTo-SecureString $env:SQL_PASSWORD_01 -AsPlainText -Force")]
    [InlineData("$token = (Get-AzAccessToken -ResourceUrl https://graph.microsoft.com).Token")]
    [InlineData("$headers = @{ Authorization = \"Bearer $($token.Token)\" }")]
    [InlineData("Connect-AzAccount -Identity -AccountId 11111111-2222-3333-4444-555555555555")]
    [InlineData("New-AzADAppCredential -ObjectId 11111111-2222-3333-4444-555555555555 -EndDate (Get-Date).AddMonths(6)")]
    [InlineData("az keyvault secret show --vault-name kv-prod-01 --name sql-password-01 --query value -o tsv")]
    [InlineData("-----BEGIN CERTIFICATE-----\nMIIC0123456789abcdef\n-----END CERTIFICATE-----")]
    public void WhatAnAdministratorWritesAllDay_Stays(string text)
    {
        Stays(text);
        Assert.Equal((SecretVerdict.Clear, new Redacted(text, 0)), RedactedCopy.LookAtMarkdown(text));
    }
}
