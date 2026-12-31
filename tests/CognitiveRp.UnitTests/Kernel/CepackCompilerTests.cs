using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CognitiveRp.Kernel.Assets;
using Xunit;

namespace CognitiveRp.UnitTests.Kernel;

public sealed class CepackCompilerTests
{
    private static string SampleCardJson(string extraLoreKeyword = "旧怀表") => JsonSerializer.Serialize(new
    {
        spec = "chara_card_v3",
        spec_version = "3.0",
        data = new
        {
            name = "林千寻",
            description = "她站在玄关，现在是{{time}}，你已经离开{{idleDuration}}。",
            personality = "外冷内热{{random:安静,话少}}",
            scenario = "雨夜客厅{{roll:1d6}}",
            system_prompt = "保持白描，最后一句={{lastMessage}}。",
            character_book = new
            {
                entries = new object[]
                {
                    new { id = 1, keys = new[] { extraLoreKeyword }, content = "那是祖父留下的银色旧怀表。", constant = false, use_regex = false, insertion_order = 10 }
                }
            }
        }
    });

    private static byte[] BuildMinimalPngWithTextChunk(string keyword, string base64Value)
    {
        using var ms = new MemoryStream();
        // PNG signature
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        static void WriteChunk(Stream s, string type, byte[] data)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
            s.Write(len);
            var typeBytes = Encoding.ASCII.GetBytes(type);
            s.Write(typeBytes);
            s.Write(data);
            // CRC32 placeholder (4 bytes)
            s.Write([0, 0, 0, 0]);
        }

        // Minimal IHDR (13 bytes)
        WriteChunk(ms, "IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
        // tEXt chunk: keyword + \0 + base64
        var textData = Encoding.ASCII.GetBytes(keyword).Concat([(byte)0]).Concat(Encoding.UTF8.GetBytes(base64Value)).ToArray();
        WriteChunk(ms, "tEXt", textData);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] BuildCharxZipWithEmbededAsset()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var cardObj = new
            {
                spec = "chara_card_v3",
                spec_version = "3.0",
                data = new
                {
                    name = "林千寻",
                    description = "她站在玄关，现在是{{time}}，你已经离开{{idleDuration}}。",
                    personality = "外冷内热{{random:安静,话少}}",
                    scenario = "雨夜客厅{{roll:1d6}}",
                    system_prompt = "保持白描，最后一句={{lastMessage}}。",
                    assets = new[]
                    {
                        new { type = "icon", uri = "embeded://assets/portrait.png", name = "main", ext = "png" }
                    },
                    character_book = new
                    {
                        entries = new object[]
                        {
                            new { id = 1, keys = new[] { "怀表" }, content = "那是祖父留下的银色旧怀表。", constant = false, use_regex = false, insertion_order = 10 }
                        }
                    }
                }
            };
            var cardEntry = zip.CreateEntry("card.json");
            using (var w = new StreamWriter(cardEntry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                w.Write(JsonSerializer.Serialize(cardObj));
            }

            var assetEntry = zip.CreateEntry("assets/portrait.png");
            using var s = assetEntry.Open();
            s.Write([1, 2, 3, 4]);
        }
        return ms.ToArray();
    }

    [Fact]
    public void CompilesPngCharxRisuMAndCepackRoundTrip_WithMacroStripAndLoreReroute()
    {
        // 1. PNG CCv3 import
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(SampleCardJson()));
        var pngBytes = BuildMinimalPngWithTextChunk("ccv3", b64);
        var fromPng = CepackCompiler.CompileFromPngBytes(pngBytes);

        Assert.Equal("林千寻", fromPng.Name);
        Assert.DoesNotContain("{{time}}", fromPng.Tier0aWorldBytes);
        Assert.DoesNotContain("{{idleDuration}}", fromPng.Tier0aWorldBytes);
        Assert.DoesNotContain("{{random:", fromPng.Tier0bActorBytes);
        Assert.DoesNotContain("{{lastMessage}}", fromPng.Tier0aWorldBytes);
        Assert.Single(fromPng.Tier2LoreEntries);
        Assert.Equal("旧怀表", fromPng.Tier2LoreEntries[0].Keys[0]);

        // 2. CHARX import with embeded:// tolerance
        var charxBytes = BuildCharxZipWithEmbededAsset();
        var fromCharx = CepackCompiler.CompileFromCharxBytes(charxBytes);
        Assert.Equal("林千寻", fromCharx.Name);
        Assert.NotEmpty(fromCharx.Assets);

        // 3. RisuM RPack round-trip + RisuM binary container (magic 0x6F, version 0x00, uint32 LE mainLen, rpack(json), end 0x00)
        var risumCardJson = JsonSerializer.Serialize(new
        {
            type = "risuM",
            module = new
            {
                name = "林千寻",
                description = "她站在玄关，现在是{{time}}。",
                lorebook = new[]
                {
                    new { key = "铜钥匙", content = "抽屉里的铜钥匙。", insertorder = 10, alwaysActive = false, useRegex = false }
                }
            }
        });
        var payloadJson = Encoding.UTF8.GetBytes(risumCardJson);
        var encoded = CepackCompiler.RPackEncode(payloadJson);
        var decoded = CepackCompiler.RPackDecode(encoded);
        Assert.Equal(payloadJson, decoded);

        using var risumMs = new MemoryStream();
        risumMs.WriteByte(0x6F);
        risumMs.WriteByte(0x00);
        Span<byte> mainLen = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(mainLen, (uint)encoded.Length);
        risumMs.Write(mainLen);
        risumMs.Write(encoded);
        risumMs.WriteByte(0x00);

        var fromRisum = CepackCompiler.CompileFromRisuMBytes(risumMs.ToArray());
        Assert.Equal("林千寻", fromRisum.Name);
        Assert.Contains(fromRisum.Tier2LoreEntries, l => l.Content.Contains("铜钥匙"));

        // 4. .cepack deterministic zip export & reload into CepackStore
        using var tmp = new TempWorkspaceDir("cepack_zip");
        var zipPath = tmp.FilePath("chihiro.cepack");
        var store = new CepackStore();
        CepackStore.WriteCepackZip(zipPath, fromPng);

        var store2 = new CepackStore();
        var reloaded = store2.LoadCepackZip(zipPath, register: true);
        Assert.Equal(fromPng.CharacterId, reloaded.CharacterId);
        Assert.NotNull(store2.GetCatalog(fromPng.CharacterId));
    }

    [Fact]
    public void CharxImport_RejectsZipBombExceeding64MB()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var cardEntry = zip.CreateEntry("card.json");
            using (var w = new StreamWriter(cardEntry.Open(), Encoding.UTF8))
            {
                w.Write(SampleCardJson());
            }

            // Create a highly compressible 65 MB zero-filled entry (zip bomb)
            var bombEntry = zip.CreateEntry("assets/huge_blob.bin", CompressionLevel.SmallestSize);
            using var bs = bombEntry.Open();
            var chunk = new byte[1024 * 1024];
            for (int i = 0; i < 65; i++)
            {
                bs.Write(chunk);
            }
        }

        var bytes = ms.ToArray();
        Assert.ThrowsAny<Exception>(() => CepackCompiler.CompileFromCharxBytes(bytes));
    }
}
