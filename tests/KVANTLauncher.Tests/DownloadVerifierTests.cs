using System.IO;
using System.Security.Cryptography;
using System.Text;
using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>
/// D3: проверка SHA-256 скачиваемых файлов (DownloadVerifier).
/// DownloadVerifier кэширует trusted_assets.json из AppContext.BaseDirectory,
/// поэтому тестовый манифест создаётся один раз до первого обращения.
/// </summary>
public sealed class TrustedAssetsFixture
{
    // SHA-256 строки "abc" (NIST): ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad
    public const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    public TrustedAssetsFixture()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "trusted_assets.json");
        string json = """
        {
          "assets": [
            {
              "id": "test-abc",
              "kind": "pinned",
              "minSize": 3,
              "sources": [
                { "url": "https://example.com/files/abc.txt", "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" }
              ]
            },
            {
              "id": "test-big",
              "kind": "pinned",
              "minSize": 1000000,
              "sources": [
                { "url": "https://example.com/files/big.bin", "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" }
              ]
            }
          ]
        }
        """;
        File.WriteAllText(path, json);
    }
}

public class DownloadVerifierTests : IClassFixture<TrustedAssetsFixture>
{
    private static string WriteTempFile(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), $"kvant-test-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void ComputeSha256_Izvestnyj_Hesh()
    {
        string path = WriteTempFile("abc");
        try
        {
            Assert.Equal(TrustedAssetsFixture.AbcSha256, DownloadVerifier.ComputeSha256(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void VerifyPinned_Hesh_Sovpal__Fail_True()
    {
        string path = WriteTempFile("abc");
        try
        {
            Assert.True(DownloadVerifier.VerifyPinned(
                "test-abc", "https://example.com/files/abc.txt", path));
            Assert.True(File.Exists(path)); // успешная проверка файл не трогает
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void VerifyPinned_Query_V_Zapise_Normalizuetsya()
    {
        // CDN добавляет подпись в query — URL должен чиститься перед сверкой
        string path = WriteTempFile("abc");
        try
        {
            Assert.True(DownloadVerifier.VerifyPinned(
                "test-abc", "https://example.com/files/abc.txt?sig=abc123&exp=999", path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void VerifyPinned_Chuzhoj_Hesh__Fail_I_File_Udalen()
    {
        string path = WriteTempFile("НЕ abc");
        Assert.False(DownloadVerifier.VerifyPinned(
            "test-abc", "https://example.com/files/abc.txt", path));
        Assert.False(File.Exists(path)); // Reject: битый файл удаляется
    }

    [Fact]
    public void VerifyPinned_Nedoverennyj_URL__Fail_I_File_Udalen()
    {
        string path = WriteTempFile("abc");
        Assert.False(DownloadVerifier.VerifyPinned(
            "test-abc", "https://evil.example.com/abc.txt", path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void VerifyPinned_Fajl_Menshe_MinSize__Fail()
    {
        string path = WriteTempFile("abc"); // 3 байта < 1_000_000
        Assert.False(DownloadVerifier.VerifyPinned(
            "test-big", "https://example.com/files/big.bin", path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void VerifyPinned_Net_Aktiva_V_Mанифесте__Fail()
    {
        string path = WriteTempFile("abc");
        Assert.False(DownloadVerifier.VerifyPinned(
            "no-such-asset", "https://example.com/files/abc.txt", path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void VerifyAgainstExpected_Sovpal_I_Ne_Sovpal()
    {
        string ok = WriteTempFile("abc");
        string bad = WriteTempFile("abc");
        try
        {
            Assert.True(DownloadVerifier.VerifyAgainstExpected(
                "test-abc", TrustedAssetsFixture.AbcSha256, ok));

            Assert.False(DownloadVerifier.VerifyAgainstExpected(
                "test-abc", new string('0', 64), bad));
            Assert.False(File.Exists(bad));
        }
        finally
        {
            if (File.Exists(ok)) File.Delete(ok);
            if (File.Exists(bad)) File.Delete(bad);
        }
    }

    [Fact]
    public void VerifyExisting_Hesh_Iz_Spiska__True()
    {
        string path = WriteTempFile("abc");
        try
        {
            Assert.True(DownloadVerifier.VerifyExisting("test-abc", path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void VerifyExisting_Chuzhoj_Hesh__Fail_I_Udalen()
    {
        string path = WriteTempFile("не тот файл");
        Assert.False(DownloadVerifier.VerifyExisting("test-abc", path));
        Assert.False(File.Exists(path));
    }
}
