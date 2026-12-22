using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DataCompressor;
using DataCompressor.Logic;

// Usage: dotnet run [-- --real <folder of .tex copies>]   (the real-file pass is skipped when no folder is given)
var checks = 0;
var failures = 0;

void Check(string name, bool condition, string detail = "")
{
    checks++;
    if (condition) return;
    failures++;
    Console.WriteLine($"FAIL {name}: {detail}");
}

var scratch = Path.Combine(Path.GetTempPath(), "kh-dcomp-tests-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(scratch);

// Builds a .tex: header from the real BuildHeader, every level filled with its own byte (level i = 0x10 + i).
byte[] MakeTex(uint format, int w, int h, int mips, bool flag = false, byte arraySize = 0, uint attribute = TexFile.Texture2D)
{
    var header = TexFile.BuildHeader(attribute, format, w, h, mips, flag, arraySize, [0, 1, 2]);
    using var ms = new MemoryStream();
    ms.Write(header);
    for (var i = 0; i < mips; i++)
    {
        var size = TexFile.MipBytes(format, Math.Max(1, w >> i), Math.Max(1, h >> i));
        ms.Write(Enumerable.Repeat((byte)(0x10 + i), (int)size).ToArray());
    }

    return ms.ToArray();
}

TexInfo Info(byte[] file) => TexFile.Parse(file.AsSpan(0, Math.Min(80, file.Length)), file.Length, out _)!;

try
{
    // ---- Mip and chain sizes ------------------------------------------------------------------------------------
    Check("mip-bc7-2048", TexFile.MipBytes(TexFile.Bc7, 2048, 2048) == 4_194_304);
    Check("mip-bc1-4", TexFile.MipBytes(TexFile.Bc1, 4, 4) == 8);
    Check("mip-bc7-1x1-one-block", TexFile.MipBytes(TexFile.Bc7, 1, 1) == 16);
    Check("mip-bc7-6x6-four-blocks", TexFile.MipBytes(TexFile.Bc7, 6, 6) == 64);
    Check("mip-bgra-3x5", TexFile.MipBytes(TexFile.B8G8R8A8, 3, 5) == 60);
    Check("mip-bgra4", TexFile.MipBytes(TexFile.B4G4R4A4, 8, 8) == 128);
    // 5,592,432: the BC7 2048x2048 12-level chain texconv wrote in the AetherPress probe (file 5,592,512 = +80 header).
    Check("chain-bc7-2048", TexFile.ChainBytes(TexFile.Bc7, 2048, 2048, 0, 12) == 5_592_432, TexFile.ChainBytes(TexFile.Bc7, 2048, 2048, 0, 12).ToString());
    Check("chain-bgra-1024-11", TexFile.ChainBytes(TexFile.B8G8R8A8, 1024, 1024, 0, 11) + 80 == 5_592_484); // probe's glove_d.tex size
    Check("levels-2048x1024", TexFile.FullChainLevels(2048, 1024) == 12);
    Check("levels-8192-capped", TexFile.FullChainLevels(8192, 8192) == 13);
    Check("levels-1", TexFile.FullChainLevels(1, 1) == 1);
    Check("levels-1000", TexFile.FullChainLevels(1000, 600) == 10);

    // ---- Header parse / build round trip -------------------------------------------------------------------------
    foreach (var (fmt, w, h, m) in new[] { (TexFile.B8G8R8A8, 64, 32, 7), (TexFile.Bc7, 128, 128, 8), (TexFile.Bc5, 256, 64, 9), (TexFile.Bc1, 16, 16, 5), (TexFile.Bc3, 1024, 512, 1) })
    {
        var f = MakeTex(fmt, w, h, m);
        var i = TexFile.Parse(f.AsSpan(0, 80), f.Length, out var err);
        Check($"parse-{TexFile.FormatName(fmt)}", i is not null && i.Format == fmt && i.Width == w && i.Height == h && i.MipCount == m && i.IsRegular && i.DataEnd == f.Length, err ?? "");
        var rebuilt = TexFile.BuildHeader(i!.Attribute, i.Format, i.Width, i.Height, i.MipCount, i.MipFlag, i.ArraySize, i.LodOffsets);
        Check($"roundtrip-{TexFile.FormatName(fmt)}", rebuilt.AsSpan().SequenceEqual(f.AsSpan(0, 80)));
    }

    // Byte 14 bit 7 is a flag, not part of the count (AetherPress read 14..15 as one ushort and rejected these files).
    var flagged = MakeTex(TexFile.B8G8R8A8, 32, 32, 6, flag: true, arraySize: 1);
    Check("flag-byte14", flagged[14] == 0x86 && flagged[15] == 1, $"{flagged[14]:X2} {flagged[15]}");
    var fi = Info(flagged);
    Check("flag-mips-6", fi.MipCount == 6 && fi.MipFlag && fi.ArraySize == 1 && fi.IsRegular, $"{fi.MipCount} {fi.MipFlag}");
    Check("flag-roundtrip", TexFile.BuildHeader(fi.Attribute, fi.Format, 32, 32, 6, fi.MipFlag, fi.ArraySize, fi.LodOffsets).AsSpan().SequenceEqual(flagged.AsSpan(0, 80)));

    string? E(byte[] f) { TexFile.Parse(f.AsSpan(0, Math.Min(80, f.Length)), f.Length, out var e); return e; }
    Check("reject-cube", E(MakeTex(TexFile.B8G8R8A8, 8, 8, 1, attribute: 0x0200_0000 | TexFile.Texture2D)) is not null);
    var zeroMips = MakeTex(TexFile.B8G8R8A8, 8, 8, 1); zeroMips[14] = 0;
    Check("reject-0-mips", E(zeroMips)?.Contains("mip") == true, E(zeroMips) ?? "");
    var manyMips = MakeTex(TexFile.B8G8R8A8, 8, 8, 1); manyMips[14] = 14;
    Check("reject-14-mips", E(manyMips) is not null);
    var unknown = MakeTex(TexFile.B8G8R8A8, 8, 8, 1); BitConverter.GetBytes(0x9999u).CopyTo(unknown, 4);
    Check("reject-unknown-format", E(unknown)?.Contains("unknown") == true);
    Check("reject-short", E(new byte[40]) is not null);
    var truncated = MakeTex(TexFile.B8G8R8A8, 16, 16, 5)[..(80 + 1024 + 256 + 10)];
    var ti = Info(truncated);
    Check("truncated-usable-2", ti.UsableMips == 2 && !ti.IsRegular, ti.UsableMips.ToString());
    var stale = MakeTex(TexFile.Bc7, 64, 64, 4); BitConverter.GetBytes(0x800050u).CopyTo(stale, 28 + 4); // Bibo+-style stale offset
    var si = Info(stale);
    Check("stale-offset-irregular", si.UsableMips == 1 && !si.IsRegular, si.UsableMips.ToString());
    Check("lod-clamped", TexFile.BuildHeader(TexFile.Texture2D, TexFile.Bc7, 4, 4, 2, false, 0, [0, 1, 2])[24] == 1);

    // ---- Dropping top mip levels: bytes copied, header rebuilt --------------------------------------------------
    var src = MakeTex(TexFile.B8G8R8A8, 16, 8, 5, flag: true, arraySize: 1);
    var srcPath = Path.Combine(scratch, "drop-src.tex");
    File.WriteAllBytes(srcPath, src);
    using (var outMs = new MemoryStream())
    {
        TexFile.WriteWithoutTopMips(srcPath, Info(src), 2, outMs);
        var d = outMs.ToArray();
        var di = Info(d);
        Check("drop-dims", di.Width == 4 && di.Height == 2 && di.MipCount == 3 && di.IsRegular && di.Format == TexFile.B8G8R8A8, $"{di.Width}x{di.Height}x{di.MipCount}");
        Check("drop-keeps-flags", di.MipFlag && di.ArraySize == 1 && di.Attribute == TexFile.Texture2D);
        var expected = src.AsSpan((int)Info(src).SurfaceOffsets[2]).ToArray();
        Check("drop-bytes-identical", d.AsSpan(80).SequenceEqual(expected), $"{d.Length - 80} vs {expected.Length}");
        Check("drop-first-level-is-old-2", d[80] == 0x12 && d[^1] == 0x14);
        Check("drop-lod-clamped", BitConverter.ToUInt32(d, 16 + 8) == 2u);
    }

    bool Throws(Action a) { try { a(); return false; } catch (Exception) { return true; } }
    var truncPath = Path.Combine(scratch, "trunc.tex");
    File.WriteAllBytes(truncPath, truncated);
    Check("drop-refuses-irregular", Throws(() => TexFile.WriteWithoutTopMips(truncPath, Info(truncated), 1, new MemoryStream())));
    Check("drop-refuses-all-levels", Throws(() => TexFile.WriteWithoutTopMips(srcPath, Info(src), 5, new MemoryStream())));
    Check("drop-refuses-0", Throws(() => TexFile.WriteWithoutTopMips(srcPath, Info(src), 0, new MemoryStream())));
    using (var bc = new MemoryStream())
    {
        var bcSrc = MakeTex(TexFile.Bc7, 4096, 4096, 13);
        var bcPath = Path.Combine(scratch, "bc.tex");
        File.WriteAllBytes(bcPath, bcSrc);
        TexFile.WriteWithoutTopMips(bcPath, Info(bcSrc), 1, bc);
        Check("drop-bc7-4096-to-2048-size", bc.Length == 5_592_512, bc.Length.ToString());
    }

    // ---- Roles from game paths ------------------------------------------------------------------------------------
    var roleCases = new (string Path, TexRole Role, bool Body)[]
    {
        ("chara/equipment/e0001/texture/v01_c0101e0001_top_d.tex", TexRole.Diffuse, false),
        ("chara/equipment/e0001/texture/v01_c0101e0001_top_n.tex", TexRole.Normal, false),
        ("chara/equipment/e0001/texture/v01_c0101e0001_top_m.tex", TexRole.Mask, false),
        ("chara/equipment/e0001/texture/v01_c0101e0001_top_s.tex", TexRole.Mask, false), // AetherPress called _s a Base
        ("chara/equipment/e6200/texture/v01_c0201e6200_top_mask.tex", TexRole.Mask, false),
        ("chara/equipment/e6200/texture/v01_c0201e6200_top_norm.tex", TexRole.Normal, false),
        ("chara/equipment/e6200/texture/v01_c0201e6200_top_base.tex", TexRole.Diffuse, false),
        ("chara/equipment/e6200/texture/v01_c0201e6200_top_id.tex", TexRole.Id, false),
        ("chara/weapon/w0101/obj/body/b0001/texture/v01_w0101b0001_n.tex", TexRole.Normal, false),
        ("Chara\\Accessory\\a0001\\texture\\v01_c0101a0001_ear_D.tex", TexRole.Diffuse, false),
        ("chara/human/c0101/obj/body/b0001/texture/c0101b0001_base.tex", TexRole.Diffuse, true),
        ("chara/human/c1801/obj/hair/h0001/texture/c1801h0001_hir_norm.tex", TexRole.Normal, true),
        ("chara/bibo_mid_base.tex", TexRole.Diffuse, true),
        ("chara/nyaughty/eve/body_d.tex", TexRole.Diffuse, true), // AetherPress's skin protection missed custom body paths
        ("chara/common/texture/skin_m.tex", TexRole.Mask, true),
        ("ui/uld/JobHudSAM0.tex", TexRole.NotCharacter, false),
        ("vfx/common/texture/x_d.tex", TexRole.NotCharacter, false),
        ("chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl", TexRole.NotCharacter, false),
        ("chara/equipment/e0001/texture/decal.tex", TexRole.Other, false),
    };
    foreach (var (p, role, body) in roleCases)
        Check($"role {p}", TexRoles.FromGamePath(p) == role && TexRoles.IsBodyPath(p) == body, $"{TexRoles.FromGamePath(p)} body={TexRoles.IsBodyPath(p)}");
    Check("combine-same", TexRoles.Combine(["chara/equipment/a/x_n.tex", "chara/equipment/b/y_norm.tex"]) == TexRole.Normal);
    Check("combine-mixed", TexRoles.Combine(["chara/equipment/a/x_n.tex", "chara/equipment/b/y_d.tex"]) == TexRole.Mixed);
    Check("combine-none", TexRoles.Combine([]) == TexRole.Unused);

    // ---- Redirects and scanning ---------------------------------------------------------------------------------
    var mods = Path.Combine(scratch, "mods");
    var modDir = "Test Mod [v1]"; // brackets: glob patterns break on these, plain enumeration must not
    var modFolder = Path.Combine(mods, modDir);
    Directory.CreateDirectory(Path.Combine(modFolder, "tex"));
    File.WriteAllText(Path.Combine(modFolder, "meta.json"), "{\"Name\":\"Test Mod\",\"Description\":\"x\\n\\nCompressed by AetherPress — Saved 1.00 MB\"}");
    File.WriteAllText(Path.Combine(modFolder, "default_mod.json"), """
        { "Name": "", "Files": {
            "chara/equipment/e0001/texture/v01_c0101e0001_top_d.tex": "tex\\top_d.tex",
            "chara/equipment/e0001/texture/v01_c0101e0001_top_n.tex": "tex/top_n.tex",
            "chara/human/c0101/obj/body/b0001/texture/c0101b0001_base.tex": "tex\\skin_d.tex",
            "chara/equipment/e0001/texture/escape_d.tex": "..\\..\\evil.tex",
            "chara/equipment/e0001/texture/rooted_d.tex": "C:\\Windows\\x.tex",
            "chara/equipment/e0001/texture/gone_d.tex": "tex\\gone.tex"
          }, "FileSwaps": { "chara/a_d.tex": "chara/b_d.tex" }, "Manipulations": [] }
        """);
    File.WriteAllText(Path.Combine(modFolder, "group_001_colour.json"), """
        { "Name": "Colour", "Type": "Single", "Options": [
            { "Name": "Red", "Files": { "chara/equipment/e0001/texture/v01_c0101e0001_top_d.tex": "tex\\red_d.tex" } },
            { "Name": "Mask", "Files": { "chara/equipment/e0001/texture/v01_c0101e0001_top_m.tex": "tex/top_m.tex",
                                          "chara/equipment/e0001/texture/v01_c0101e0001_top_id.tex": "tex/top_id.tex" } } ] }
        """);
    File.WriteAllText(Path.Combine(modFolder, "group_002_broken.json"), "{ not json");
    File.WriteAllBytes(Path.Combine(modFolder, "tex", "top_d.tex"), MakeTex(TexFile.B8G8R8A8, 64, 64, 1));
    File.WriteAllBytes(Path.Combine(modFolder, "tex", "red_d.tex"), MakeTex(TexFile.B8G8R8A8, 128, 128, 8));
    File.WriteAllBytes(Path.Combine(modFolder, "tex", "top_n.tex"), MakeTex(TexFile.Bc7, 128, 128, 8));
    File.WriteAllBytes(Path.Combine(modFolder, "tex", "skin_d.tex"), MakeTex(TexFile.B8G8R8A8, 64, 64, 1));
    File.WriteAllBytes(Path.Combine(modFolder, "tex", "top_m.tex"), MakeTex(TexFile.B8G8R8A8, 32, 32, 6));
    File.WriteAllBytes(Path.Combine(modFolder, "tex", "top_id.tex"), MakeTex(TexFile.B8G8R8A8, 32, 32, 1));
    File.WriteAllBytes(Path.Combine(modFolder, "tex", "unused_d.tex"), MakeTex(TexFile.B8G8R8A8, 32, 32, 1));

    var problems = new List<string>();
    var redirects = ModScanner.ReadRedirects(modFolder, problems);
    Check("redirect-count", redirects.Count == 7, string.Join(",", redirects.Keys));
    Check("redirect-forward-slash", redirects.ContainsKey("tex/top_d.tex") && redirects.ContainsKey("tex/top_n.tex"));
    Check("redirect-escape-refused", !redirects.Keys.Any(k => k.Contains("evil")) && problems.Any(p => p.Contains("evil")), string.Join(" | ", problems));
    Check("redirect-rooted-refused", !redirects.Keys.Any(k => k.Contains("Windows", StringComparison.OrdinalIgnoreCase)));
    Check("redirect-bad-json-reported", problems.Any(p => p.StartsWith("group_002_broken.json")), string.Join(" | ", problems));
    Check("redirect-fileswaps-ignored", !redirects.Values.Any(v => v.Contains("chara/b_d.tex")));
    Check("contained-plain", ModScanner.ContainedRel(@"C:\m\", "a\\b.tex") == "a/b.tex");
    Check("contained-dotdot", ModScanner.ContainedRel(@"C:\m\", "a\\..\\..\\b.tex") is null);
    Check("contained-empty", ModScanner.ContainedRel(@"C:\m\", " ") is null);
    Check("folder-name-rules", ModScanner.IsPlainFolderName("Test Mod [v1]") && !ModScanner.IsPlainFolderName("..") && !ModScanner.IsPlainFolderName("a\\b") && !ModScanner.IsPlainFolderName(""));

    var scan = ModScanner.Scan(mods, modDir, "Test Mod", CancellationToken.None);
    Check("scan-tagged", scan.AetherPressTagged);
    Check("scan-6-textures", scan.Textures.Count == 6, string.Join(",", scan.Textures.Select(t => t.Rel)));
    Check("scan-missing-reported", scan.Problems.Any(p => p.Contains("gone.tex")), string.Join(" | ", scan.Problems));
    Check("scan-unused-not-listed", scan.Textures.All(t => !t.Rel.Contains("unused")));
    Check("scan-skin-body", scan.Textures.Single(t => t.Rel == "tex/skin_d.tex").Body);
    Check("scan-bad-folder", ModScanner.Scan(mods, "..", "x", CancellationToken.None).Problems.Count == 1);

    // ---- Planner -----------------------------------------------------------------------------------------------------
    TexEntry Entry(string gamePath, byte[] file, string rel = "t.tex")
    {
        var info = TexFile.Parse(file.AsSpan(0, Math.Min(80, file.Length)), file.Length, out var err);
        return new TexEntry(rel, [gamePath], TexRoles.FromGamePath(gamePath), TexRoles.IsBodyPath(gamePath), info, err, file.Length, DateTime.UnixEpoch);
    }

    var bc7 = new RolePolicy { Format = TargetFormat.Bc7 };
    var keep = new RolePolicy { Format = TargetFormat.Keep };
    const string D = "chara/equipment/e0001/texture/v01_c0101e0001_top_d.tex";
    const string N = "chara/equipment/e0001/texture/v01_c0101e0001_top_n.tex";

    var p1 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 2048, 2048, 1)), bc7, true, false);
    Check("plan-bgra-to-bc7", p1.Change && p1.Steps == PlanSteps.ConvertOnly && p1.NewFormat == TexFile.Bc7 && p1.NewSize == 5_592_512, $"{p1.Reason} {p1.NewSize}");
    Check("plan-saving", p1.Saving == 80 + 2048L * 2048 * 4 - 5_592_512 && p1.VramSaving == 2048L * 2048 * 4 - 5_592_432, $"{p1.Saving} {p1.VramSaving}");

    // AetherPress turned a BC7 normal into 4x larger BGRA; here an already compressed texture is never re-encoded.
    var p2 = Planner.Plan(Entry(N, MakeTex(TexFile.Bc7, 2048, 2048, 12)), keep, true, false);
    Check("plan-bc7-normal-kept", !p2.Change && p2.Reason == "already compressed", p2.Reason);
    var p2b = Planner.Plan(Entry(N, MakeTex(TexFile.Bc7, 2048, 2048, 12)), bc7, true, false);
    Check("plan-bc7-never-reencoded", !p2b.Change && p2b.Reason == "already compressed", p2b.Reason);
    var p2c = Planner.Plan(Entry(N, MakeTex(TexFile.Bc5, 1024, 1024, 11)), bc7, true, false);
    Check("plan-bc5-never-reencoded", !p2c.Change, p2c.Reason);

    var p3 = Planner.Plan(Entry(N, MakeTex(TexFile.Bc7, 4096, 4096, 13)), new RolePolicy { Format = TargetFormat.Keep, MaxSide = 2048 }, true, false);
    Check("plan-bc7-4k-drop", p3.Change && p3.Steps == PlanSteps.DropOnly && p3.Drop == 1 && p3.NewWidth == 2048 && p3.NewSize == 5_592_512, $"{p3.Steps} {p3.NewSize}");

    var p4 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 4096, 4096, 1)), new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 2048 }, true, false);
    Check("plan-convert-then-drop", p4.Change && p4.Steps == PlanSteps.ConvertThenDrop && p4.Drop == 1 && p4.NewSize == 5_592_512, $"{p4.Steps} {p4.NewSize}");
    var p5 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 4096, 4096, 13)), new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 1024 }, true, false);
    Check("plan-drop-then-convert", p5.Change && p5.Steps == PlanSteps.DropThenConvert && p5.Drop == 2 && p5.NewWidth == 1024 &&
                                    p5.NewSize == 80 + TexFile.ChainBytes(TexFile.Bc7, 1024, 1024, 0, 11), $"{p5.Steps} {p5.NewSize}");
    var p6 = Planner.Plan(Entry(D, MakeTex(TexFile.Bc7, 4096, 4096, 1)), new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 2048 }, true, false);
    Check("plan-no-stored-levels", !p6.Change && p6.Reason.Contains("no smaller copy"), p6.Reason);
    var p7 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 394, 338, 1)), bc7, true, false);
    Check("plan-not-multiple-of-4", !p7.Change && p7.Reason.Contains("multiple of 4"), p7.Reason);
    var p8 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 1000, 600, 10)), new RolePolicy { Format = TargetFormat.Keep, MaxSide = 256 }, true, false);
    Check("plan-bgra-uneven-ok", p8.Change && p8.Drop == 2 && p8.NewWidth == 250 && p8.NewHeight == 150, $"{p8.Reason}");
    var p9 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 1000, 600, 10)), new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 256 }, true, false);
    Check("plan-bc-needs-multiple-of-4-after-drop", p9.Change && p9.Drop == 0 && p9.Steps == PlanSteps.ConvertOnly && p9.Reason.Contains("halved"), p9.Reason);
    var p10 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 1536, 1024, 1)), new RolePolicy { Format = TargetFormat.Keep, MaxSide = 512 }, true, false);
    Check("plan-bgra-no-levels-keep", !p10.Change && p10.Reason.Contains("no smaller copy"), p10.Reason);
    var p11 = Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 64, 64, 1)), keep, true, false);
    Check("plan-keep-rule", !p11.Change && p11.Reason.Contains("within your rule"), p11.Reason);
    var p12 = Planner.Plan(Entry(D, MakeTex(TexFile.B4G4R4A4, 64, 64, 1)), bc7, true, false);
    Check("plan-bgra4-not-converted", !p12.Change && p12.Reason.Contains("not converted"), p12.Reason);

    var skin = Entry("chara/human/c0101/obj/body/b0001/texture/c0101b0001_base.tex", MakeTex(TexFile.B8G8R8A8, 64, 64, 1));
    Check("plan-body-protected", !Planner.Plan(skin, bc7, true, false).Change);
    Check("plan-body-unprotected", Planner.Plan(skin, bc7, false, false).Change);
    Check("plan-excluded", Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 64, 64, 1)), bc7, true, true).Reason == "excluded by you");
    Check("plan-id", Planner.Plan(Entry("chara/equipment/e1/texture/x_id.tex", MakeTex(TexFile.B8G8R8A8, 64, 64, 1)), bc7, false, false).Reason.StartsWith("ID map"));
    Check("plan-ui", !Planner.Plan(Entry("ui/icon/000000/000001.tex", MakeTex(TexFile.B8G8R8A8, 64, 64, 1)), bc7, false, false).Change);
    Check("plan-other", !Planner.Plan(Entry("chara/equipment/e1/texture/decal.tex", MakeTex(TexFile.B8G8R8A8, 64, 64, 1)), bc7, false, false).Change);
    Check("plan-irregular", Planner.Plan(Entry(D, truncated), bc7, true, false).Reason.StartsWith("irregular"));
    Check("plan-unreadable", Planner.Plan(Entry(D, unknown), bc7, true, false).Reason.StartsWith("unreadable"));
    Check("plan-flagged-ok", Planner.Plan(Entry(D, MakeTex(TexFile.B8G8R8A8, 64, 64, 7, flag: true)), bc7, true, false).Change);

    var config = new Configuration();
    config.Normalize();
    var modPlan = Planner.PlanMod(scan, config);
    Check("planmod-changes", modPlan.ChangeCount == 2 && modPlan.Changes.All(c => c.Entry.Role == TexRole.Diffuse), string.Join(",", modPlan.Changes.Select(c => c.Entry.Rel)));
    Check("planmod-saving-sum", modPlan.Saving == modPlan.Changes.Sum(c => c.Entry.Size - c.NewSize) && modPlan.Saving > 0);
    config.SetExcluded(modDir, "TEX/TOP_D.TEX", true);
    Check("planmod-exclude-file", Planner.PlanMod(scan, config).ChangeCount == 1);
    config.SetExcluded(modDir, "tex/top_d.tex", false);
    Check("planmod-unexclude", Planner.PlanMod(scan, config).ChangeCount == 2 && !config.Excluded!.ContainsKey(modDir));
    config.SetModExcluded(modDir, true);
    Check("planmod-exclude-mod", Planner.PlanMod(scan, config).ChangeCount == 0);
    config.SetModExcluded(modDir, false);

    // ---- Settings defaults and import -------------------------------------------------------------------------------
    var fresh = new Configuration();
    Check("normalize-fills", fresh.Normalize() && fresh.Diffuse!.Format == TargetFormat.Bc7 && fresh.Normal!.Format == TargetFormat.Keep &&
                             fresh.Mask!.Format == TargetFormat.Keep && fresh.OnInstall == InstallMode.Off && fresh.ProtectBody);
    Check("normalize-stable", !fresh.Normalize());
    var weird = new Configuration { Diffuse = new RolePolicy { MaxSide = 3000, Format = (TargetFormat)9 }, BackupCapGb = 0, OnInstall = (InstallMode)7 };
    weird.Normalize();
    Check("normalize-clamps", weird.Diffuse!.MaxSide == 0 && weird.Diffuse.Format == TargetFormat.Keep && weird.BackupCapGb == 1 && weird.OnInstall == InstallMode.Off);

    const string apJson = """
        { "$type": "PenumbraTextureWatcher.Configuration, AetherPress", "Version": 3, "PenumbraPath": "C:\\XIVMods",
          "AutomaticallyCompressNewMods": true, "AutomaticallyCompressEquippedItems": false, "SkipSkinTextures": true,
          "BaseScale": "2K", "BaseFormat": "BC7", "BaseFilter": "Bicubic", "NormalScale": "4K", "NormalFormat": "8.8.8.8 BGRA",
          "NormalFilter": "Bicubic", "MaskScale": "2K", "MaskFormat": "BC7", "MaskFilter": "Bicubic" }
        """;
    var imported = new Configuration();
    var note = LegacyImport.Apply(apJson, imported);
    imported.Normalize();
    Check("import-diffuse", imported.Diffuse is { Format: TargetFormat.Bc7, MaxSide: 2048 });
    Check("import-normal", imported.Normal is { Format: TargetFormat.Keep, MaxSide: 4096 });
    // Masks stay uncompressed (the user's rule): AetherPress's mask rule (BC7 2K here) is ignored and the note says so.
    Check("import-mask-ignored", imported.Mask is { Format: TargetFormat.Keep, MaxSide: 0 } && note!.Contains("mask rule is ignored"), note ?? "");
    Check("import-auto-becomes-ask", imported.OnInstall == InstallMode.Ask && note!.Contains("asks first"), note ?? "");
    Check("import-protect", imported.ProtectBody);
    var bc5 = new Configuration();
    var bc5Note = LegacyImport.Apply(apJson.Replace("\"8.8.8.8 BGRA\"", "\"BC5\"").Replace("\"AutomaticallyCompressNewMods\": true", "\"AutomaticallyCompressNewMods\": false"), bc5);
    Check("import-bc5-to-bc7", bc5.Normal!.Format == TargetFormat.Bc7 && bc5Note!.Contains("BC5") && bc5.OnInstall == InstallMode.Off, bc5Note ?? "");
    Check("import-not-aetherpress", LegacyImport.Apply("{\"Version\":1}", new Configuration()) is null && LegacyImport.Apply("not json", new Configuration()) is null);

    // The user's own AetherPress settings, read in place (never copied, never written). No-op elsewhere.
    var appData = Environment.GetEnvironmentVariable("APPDATA");
    var apPath = appData is null ? null : Path.Combine(appData, "XIVLauncher", "pluginConfigs", "AetherPress.json");
    if (apPath is not null && File.Exists(apPath))
    {
        var before = File.GetLastWriteTimeUtc(apPath);
        var mine = new Configuration();
        Check("import-local-file", LegacyImport.Apply(File.ReadAllText(apPath), mine) is not null);
        Check("import-local-untouched", File.GetLastWriteTimeUtc(apPath) == before);
        mine.Normalize();
        Check("import-local-mask-keep", mine.Mask is { Format: TargetFormat.Keep, MaxSide: 0 }, $"{mine.Mask?.Format}/{mine.Mask?.MaxSide}");
        Console.WriteLine($"  local AetherPress.json -> diffuse {mine.Diffuse?.Format}/{mine.Diffuse?.MaxSide}, normal {mine.Normal?.Format}/{mine.Normal?.MaxSide}, " +
                          $"mask {mine.Mask?.Format}/{mine.Mask?.MaxSide}, on install {mine.OnInstall}, protect {mine.ProtectBody}");
    }

    // ---- Masks are never compressed (the user's standing rule) ------------------------------------------------------
    var handMask = new Configuration { Mask = new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 2048 } };
    Check("mask-config-loads-as-keep", handMask.Normalize() && handMask.Mask is { Format: TargetFormat.Keep, MaxSide: 0 }, $"{handMask.Mask?.Format}/{handMask.Mask?.MaxSide}");
    var keptMask = new Configuration();
    keptMask.Normalize();
    Check("mask-normalize-stable", !keptMask.Normalize());
    const string M = "chara/equipment/e0001/texture/v01_c0101e0001_top_m.tex";
    var maskPlan = Planner.Plan(Entry(M, MakeTex(TexFile.B8G8R8A8, 4096, 4096, 13)), new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 2048 }, false, false);
    Check("mask-planner-skips-hand-policy", !maskPlan.Change && maskPlan.Reason.Contains("mask"), maskPlan.Reason);
    var legacyS = Planner.Plan(Entry("chara/equipment/e0001/texture/v01_c0101e0001_top_s.tex", MakeTex(TexFile.B8G8R8A8, 256, 256, 9)), bc7, false, false);
    Check("mask-planner-skips-legacy-s", !legacyS.Change, legacyS.Reason);
    // A configuration object with a mask rule set by hand and never normalized: still nothing planned for masks.
    var rawMask = new Configuration { Diffuse = Configuration.DefaultDiffuse(), Normal = Configuration.DefaultNormal(),
                                      Mask = new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 512 }, ProtectBody = false };
    var rawPlan = Planner.PlanMod(scan, rawMask);
    Check("mask-planmod-skips", rawPlan.Textures.Any(t => t.Entry.Role == TexRole.Mask) && !rawPlan.Changes.Any(t => t.Entry.Role == TexRole.Mask),
          string.Join(",", rawPlan.Changes.Select(c => c.Entry.Rel)));
    Check("mask-policy-for-keep", rawMask.PolicyFor(TexRole.Mask) is { Format: TargetFormat.Keep, MaxSide: 0 });

    // ---- Backup folder: chosen by the user, validated ---------------------------------------------------------------
    var fakeMods = Path.Combine(scratch, "XIVMods");
    var fakeGame = Path.Combine(scratch, "FINAL FANTASY XIV - A Realm Reborn");
    var fakeHome = Path.Combine(scratch, "pluginConfigs", "DataCompressor");
    var forbidden = new (string Label, string? Root)[] { ("the Penumbra mod folder", fakeMods), ("the game folder", fakeGame), ("DataCompressor's own folder", fakeHome) };
    string? Place(string? path) => BackupFolder.CheckPlace(path, forbidden);
    Check("folder-none", Place(null) is not null && Place("  ") is not null);
    Check("folder-relative-refused", Place(@"backups\dc")?.Contains("full path") == true, Place(@"backups\dc") ?? "");
    Check("folder-in-mods-refused", Place(Path.Combine(fakeMods, "Backups"))?.Contains("Penumbra mod folder") == true, Place(Path.Combine(fakeMods, "Backups")) ?? "");
    Check("folder-is-mods-refused", Place(fakeMods + Path.DirectorySeparatorChar) is not null && Place(fakeMods.ToUpperInvariant()) is not null);
    Check("folder-in-game-refused", Place(Path.Combine(fakeGame, "game", "x"))?.Contains("game folder") == true);
    Check("folder-in-home-refused", Place(Path.Combine(fakeHome, "staging"))?.Contains("DataCompressor's own folder") == true);
    Check("folder-dotdot-into-mods-refused", Place(Path.Combine(scratch, "other", "..", "XIVMods", "b")) is not null);
    Check("folder-sibling-prefix-ok", Place(fakeMods + "2") is null && Place(Path.Combine(scratch, "DCBackups")) is null, Place(fakeMods + "2") ?? "");
    Check("folder-unknown-root-refused", BackupFolder.CheckPlace(Path.Combine(scratch, "DCBackups"), [("the Penumbra mod folder", null)])?.Contains("unknown") == true);
    var chosen = Path.Combine(scratch, "DCBackups", "new");
    Check("folder-created-and-writable", BackupFolder.Validate(chosen, forbidden) is null && Directory.Exists(chosen) && !Directory.EnumerateFileSystemEntries(chosen).Any());
    var aFile = Path.Combine(scratch, "plainfile");
    File.WriteAllBytes(aFile, [1]);
    Check("folder-cannot-create-refused", BackupFolder.Validate(Path.Combine(aFile, "sub"), forbidden) is not null);
    Check("folder-change-refused-with-backups", BackupFolder.CanChange(3)?.Contains("Restore or forget the 3 backups first") == true, BackupFolder.CanChange(3) ?? "");
    Check("folder-change-one", BackupFolder.CanChange(1)?.Contains("the 1 backup first") == true, BackupFolder.CanChange(1) ?? "");
    Check("folder-change-ok-empty", BackupFolder.CanChange(0) is null);
    var noFolder = new Configuration { BackupFolder = "   " };
    noFolder.Normalize();
    Check("folder-blank-is-none", noFolder.BackupFolder is null && new Configuration().BackupFolder is null);
    Check("compress-needs-folder", BackupFolder.CompressBlock(null)?.Contains("Settings") == true && BackupFolder.CompressBlock(chosen) is null);

    // ---- New installs: Automatic needs a backup folder ----------------------------------------------------------------
    Check("install-off", InstallPolicy.Decide(InstallMode.Off, true).Action == InstallAction.None);
    Check("install-ask", InstallPolicy.Decide(InstallMode.Ask, false) is { Action: InstallAction.Ask, Why: null });
    Check("install-auto", InstallPolicy.Decide(InstallMode.Automatic, true) is { Action: InstallAction.Compress, Why: null });
    var autoNoFolder = InstallPolicy.Decide(InstallMode.Automatic, false);
    Check("install-auto-without-folder-asks", autoNoFolder.Action == InstallAction.Ask && autoNoFolder.Why?.Contains("backup folder") == true, autoNoFolder.Why ?? "");

    // ---- Atomic writes -----------------------------------------------------------------------------------------------
    var target = Path.Combine(scratch, "atomic.bin");
    File.WriteAllBytes(target, [1, 2, 3]);
    AtomicFile.WriteAllBytes(target, [9, 9]);
    Check("atomic-replaced", File.ReadAllBytes(target).SequenceEqual(new byte[] { 9, 9 }) && !File.Exists(target + AtomicFile.TempSuffix));
    Check("atomic-throw-keeps-target", Throws(() => AtomicFile.Write(target, s => { s.WriteByte(7); throw new IOException("disk full"); })) &&
                                       File.ReadAllBytes(target).SequenceEqual(new byte[] { 9, 9 }) && !File.Exists(target + AtomicFile.TempSuffix));
    if (OperatingSystem.IsWindows())
    {
        using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read)) // a reader without delete sharing (like the game)
            Check("atomic-locked-fails-cleanly", Throws(() => AtomicFile.WriteAllBytes(target, [5])) && !File.Exists(target + AtomicFile.TempSuffix));
        Check("atomic-locked-target-intact", File.ReadAllBytes(target).SequenceEqual(new byte[] { 9, 9 }));
    }

    // ---- Backups: back up, record, restore, conflicts, rotation -----------------------------------------------------
    var store = new BackupStore(Path.Combine(scratch, "backups"));
    var bMod = Path.Combine(scratch, "bmod");
    Directory.CreateDirectory(Path.Combine(bMod, "a"));
    var orig = MakeTex(TexFile.B8G8R8A8, 64, 64, 1);
    var bFile = Path.Combine(bMod, "a", "x_d.tex");
    File.WriteAllBytes(bFile, orig);
    var entry = store.EnsureBackup("bmod", "B Mod", bMod, "a/x_d.tex");
    var backupCopy = Path.Combine(store.Root, "bmod", "files", "a", "x_d.tex");
    Check("backup-copy", File.ReadAllBytes(backupCopy).SequenceEqual(orig) && entry.OriginalSize == orig.Length);
    Check("backup-hash", entry.OriginalSha256 == AtomicFile.Sha256(bFile));
    File.WriteAllBytes(bFile, [1, 2, 3, 4]); // our "compressed" output
    store.RecordWritten("bmod", "a/x_d.tex", 4, AtomicFile.Sha256(bFile));
    var again = store.EnsureBackup("bmod", "B Mod", bMod, "A/X_D.TEX");
    Check("backup-first-wins", again.OriginalSha256 == entry.OriginalSha256 && File.ReadAllBytes(backupCopy).SequenceEqual(orig));
    Check("backup-list", store.List() is [{ ModDir: "bmod", Files: 1 }] l && l[0].Bytes == orig.Length);
    var r1 = store.Restore("bmod", bMod, force: false);
    Check("restore-ok", r1.Restored == 1 && r1.Complete && File.ReadAllBytes(bFile).SequenceEqual(orig), string.Join(" | ", r1.Errors.Concat(r1.Conflicts)));
    Check("restore-clears-backup", !Directory.Exists(Path.Combine(store.Root, "bmod")));

    store.EnsureBackup("bmod", "B Mod", bMod, "a/x_d.tex");
    File.WriteAllBytes(bFile, [1, 2, 3, 4]);
    store.RecordWritten("bmod", "a/x_d.tex", 4, AtomicFile.Sha256(bFile));
    File.WriteAllBytes(bFile, [5, 5, 5]); // the mod was updated afterwards
    var r2 = store.Restore("bmod", bMod, force: false);
    Check("restore-conflict-skipped", r2.Restored == 0 && r2.Conflicts.Count == 1 && File.ReadAllBytes(bFile).SequenceEqual(new byte[] { 5, 5, 5 }));
    Check("restore-conflict-keeps-backup", File.Exists(backupCopy));
    var r3 = store.Restore("bmod", bMod, force: true);
    Check("restore-forced", r3.Restored == 1 && File.ReadAllBytes(bFile).SequenceEqual(orig));

    store.EnsureBackup("bmod", "B Mod", bMod, "a/x_d.tex");
    File.Delete(bFile);
    Check("restore-missing-target", store.Restore("bmod", bMod, false).Restored == 1 && File.ReadAllBytes(bFile).SequenceEqual(orig));

    store.EnsureBackup("bmod", "B Mod", bMod, "a/x_d.tex");
    File.WriteAllBytes(backupCopy, [0]); // damaged backup
    var r4 = store.Restore("bmod", bMod, true);
    Check("restore-damaged-refused", r4.Restored == 0 && r4.Errors.Count == 1 && File.ReadAllBytes(bFile).SequenceEqual(orig), string.Join("|", r4.Errors));
    store.Forget("bmod");
    Check("forget", store.List().Count == 0);

    // Per mod: each mod has its own folder and index; forgetting or restoring one leaves the others alone, and a
    // file of the user's own in the chosen folder is never deleted by Forget or the partial clean-up.
    var cMod = Path.Combine(scratch, "cmod");
    Directory.CreateDirectory(cMod);
    File.WriteAllBytes(Path.Combine(cMod, "c_d.tex"), orig);
    File.WriteAllBytes(bFile, orig);
    store.EnsureBackup("bmod", "B Mod", bMod, "a/x_d.tex");
    store.EnsureBackup("cmod", "C Mod", cMod, "c_d.tex");
    Check("per-mod-index", File.Exists(Path.Combine(store.Root, "bmod", "manifest.json")) && File.Exists(Path.Combine(store.Root, "cmod", "manifest.json")) &&
                           store.List().Count == 2);
    var usersOwn = Path.Combine(store.Root, "cmod", "my notes.txt");
    File.WriteAllText(usersOwn, "mine");
    var usersPartial = Path.Combine(store.Root, "my download.partial");
    File.WriteAllText(usersPartial, "mine");
    store.Forget("cmod");
    Check("forget-one-mod-only", store.List() is [{ ModDir: "bmod" }] && File.Exists(usersOwn) && !File.Exists(Path.Combine(store.Root, "cmod", "manifest.json")));
    Check("restore-one-mod-only", store.Restore("bmod", bMod, false).Restored == 1 && store.List().Count == 0 && File.Exists(usersOwn));
    Check("clean-partials-only-backup-files", store.CleanPartials() == 0 && File.Exists(usersPartial));
    AtomicFile.TryDelete(usersOwn);
    AtomicFile.TryDelete(usersPartial);

    Directory.CreateDirectory(Path.Combine(store.Root, "x", "files"));
    File.WriteAllBytes(Path.Combine(store.Root, "x", "files", "y.tex" + BackupStore.PartialSuffix), [1]);
    Check("clean-partials-skips-folder-without-index", store.CleanPartials() == 0 && File.Exists(Path.Combine(store.Root, "x", "files", "y.tex" + BackupStore.PartialSuffix)));
    Directory.Delete(Path.Combine(store.Root, "x"), true);
    Check("bad-mod-name-refused", Throws(() => store.EnsureBackup("..", "x", bMod, "a/x_d.tex")));
    Check("bad-rel-refused", Throws(() => store.EnsureBackup("bmod", "x", bMod, "../../escape.tex")));

    var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    var rows = new[]
    {
        new BackupSummary("c", "C", 1, 300, t0, t0.AddDays(3)),
        new BackupSummary("a", "A", 1, 500, t0, t0.AddDays(1)),
        new BackupSummary("b", "B", 1, 400, t0, t0.AddDays(2)),
    };
    Check("prune-oldest-first", BackupStore.PickPrune(rows, 700).Select(b => b.ModDir).SequenceEqual(["a"]));
    Check("prune-two", BackupStore.PickPrune(rows, 299).Select(b => b.ModDir).SequenceEqual(["a", "b", "c"]));
    Check("prune-none", BackupStore.PickPrune(rows, 1200).Count == 0);
    Check("room-ok", BackupStore.CheckRoom(1_000, 1_000, 10_000, 10L << 30, 100) is null);
    Check("room-cap", BackupStore.CheckRoom(9_000, 2_000, 10_000, 10L << 30, 100)?.Contains("cap") == true);
    Check("room-disk", BackupStore.CheckRoom(0, 1L << 30, 100L << 30, 1L << 30, 1L << 20)?.Contains("disk") == true);
    Check("units", Units.Bytes(5_592_512) == "5.3 MB" && Units.Bytes(3L << 30) == "3.00 GB" && Units.Bytes(-2048) == "-2 KB");
    Check("units-count", Units.Count(1, "mod", "mods") == "1 mod" && Units.Count(0, "mod", "mods") == "0 mods" && Units.Count(2, "mod", "mods") == "2 mods");

    // ---- Apply end to end (fake converter) --------------------------------------------------------------------------
    var staging = Path.Combine(scratch, "staging");
    var aStore = new BackupStore(Path.Combine(scratch, "abackups"));
    var conv = new FakeConverter();
    var aMods = Path.Combine(scratch, "amods");
    void Put(string rel, byte[] data) { var p = Path.Combine(aMods, "AMod", rel.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, data); }
    var aDiffuse = MakeTex(TexFile.B8G8R8A8, 256, 256, 1);
    var aNormal = MakeTex(TexFile.Bc7, 512, 512, 10);
    Put("t/a_d.tex", aDiffuse);
    Put("t/a_n.tex", aNormal);
    Put("t/b_d.tex", MakeTex(TexFile.B8G8R8A8, 128, 128, 8));
    File.WriteAllText(Path.Combine(aMods, "AMod", "default_mod.json"), """
        { "Files": { "chara/equipment/e1/texture/v01_c0101e0001_top_d.tex": "t\\a_d.tex",
                     "chara/equipment/e1/texture/v01_c0101e0001_top_n.tex": "t\\a_n.tex",
                     "chara/equipment/e1/texture/v01_c0101e0001_glv_d.tex": "t\\b_d.tex" } }
        """);
    File.WriteAllBytes(Path.Combine(aMods, "AMod", "t", "a_d.tex" + AtomicFile.TempSuffix), [0xA5]); // unrelated file
    var aFolder = Path.Combine(aMods, "AMod");
    var aConfig = new Configuration();
    aConfig.Normalize();
    aConfig.Normal = new RolePolicy { Format = TargetFormat.Keep, MaxSide = 256 };
    var aPlan = Planner.PlanMod(ModScanner.Scan(aMods, "AMod", "A Mod", CancellationToken.None), aConfig);
    Check("apply-plan-3", aPlan.ChangeCount == 3, string.Join(",", aPlan.Textures.Select(t => t.Entry.Rel + ":" + t.Reason)));
    var steps = new List<(int Done, int Total, string Text)>();
    var result = await Applier.ApplyAsync(aPlan, aFolder, aStore, conv, staging, (d, n, s) => steps.Add((d, n, s)), CancellationToken.None);
    Check("apply-progress-counts", string.Join(",", steps.Select(p => p.Done + "/" + p.Total)) == "0/3,1/3,2/3,3/3",
          string.Join(" | ", steps));
    Check("apply-progress-text", steps[0].Text.StartsWith("A Mod: 1/3 ", StringComparison.Ordinal) && steps[^1].Text == "A Mod: 3/3 done",
          string.Join(" | ", steps.Select(p => p.Text)));
    Check("apply-written-3", result.Written == 3 && result.Failed == 0, string.Join(" | ", result.Files.Select(f => f.Rel + ": " + f.Message)));
    var newD = TexFile.ReadInfo(Path.Combine(aFolder, "t", "a_d.tex"), out _)!;
    Check("apply-diffuse-bc7", newD.Format == TexFile.Bc7 && newD.Width == 256 && newD.IsRegular);
    var newN = TexFile.ReadInfo(Path.Combine(aFolder, "t", "a_n.tex"), out _)!;
    Check("apply-normal-dropped", newN.Format == TexFile.Bc7 && newN.Width == 256 && newN.MipCount == 9);
    Check("apply-normal-bytes-are-old-level-1", File.ReadAllBytes(Path.Combine(aFolder, "t", "a_n.tex")).AsSpan(80).SequenceEqual(aNormal.AsSpan((int)Info(aNormal).SurfaceOffsets[1])));
    Check("apply-saved", result.Saved == aPlan.Saving, $"{result.Saved} vs {aPlan.Saving}");
    Check("apply-unowned-temp-preserved", File.Exists(Path.Combine(aFolder, "t", "a_d.tex" + AtomicFile.TempSuffix)) && File.ReadAllBytes(Path.Combine(aFolder, "t", "a_d.tex" + AtomicFile.TempSuffix)).SequenceEqual(new byte[] { 0xA5 }));
    Check("apply-staging-empty", !Directory.EnumerateFiles(staging).Any());
    var manifest = aStore.Load("AMod")!;
    Check("apply-manifest-3", manifest.Files.Count == 3 && manifest.Files.All(f => f.WrittenSha256 is not null));
    Check("apply-manifest-written-hash", manifest.Files.Single(f => f.Rel == "t/a_d.tex").WrittenSha256 == AtomicFile.Sha256(Path.Combine(aFolder, "t", "a_d.tex")));
    Check("apply-converter-calls", conv.Calls == 2, conv.Calls.ToString());

    // Run again with a smaller size: our own output may be shrunk further; the backup keeps the true original.
    aConfig.Diffuse = new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 128 };
    var aPlan2 = Planner.PlanMod(ModScanner.Scan(aMods, "AMod", "A Mod", CancellationToken.None), aConfig);
    var result2 = await Applier.ApplyAsync(aPlan2, aFolder, aStore, conv, staging, null, CancellationToken.None);
    Check("apply-again", result2.Written == 1 && TexFile.ReadInfo(Path.Combine(aFolder, "t", "a_d.tex"), out _)!.Width == 128,
          string.Join(" | ", result2.Files.Select(f => f.Rel + ": " + f.Message)));
    Check("apply-again-original-kept", File.ReadAllBytes(Path.Combine(aStore.Root, "AMod", "files", "t", "a_d.tex")).SequenceEqual(aDiffuse));

    var restored = aStore.Restore("AMod", aFolder, false);
    Check("apply-restore-all", restored.Restored == 3 && restored.Complete && File.ReadAllBytes(Path.Combine(aFolder, "t", "a_d.tex")).SequenceEqual(aDiffuse) &&
                               File.ReadAllBytes(Path.Combine(aFolder, "t", "a_n.tex")).SequenceEqual(aNormal), string.Join("|", restored.Errors.Concat(restored.Conflicts)));

    // Failures keep the original and make no backup.
    aConfig.Diffuse = new RolePolicy { Format = TargetFormat.Bc7 };
    aConfig.Normal = new RolePolicy();
    var aPlan3 = Planner.PlanMod(ModScanner.Scan(aMods, "AMod", "A Mod", CancellationToken.None), aConfig);
    conv.Mode = FakeConverter.Fault.Throw;
    var r5 = await Applier.ApplyAsync(aPlan3, aFolder, aStore, conv, staging, null, CancellationToken.None);
    Check("fail-throw-kept", r5.Written == 0 && r5.Failed == 2 && File.ReadAllBytes(Path.Combine(aFolder, "t", "a_d.tex")).SequenceEqual(aDiffuse) && aStore.Load("AMod") is null);
    conv.Mode = FakeConverter.Fault.WrongSize;
    var r6 = await Applier.ApplyAsync(aPlan3, aFolder, aStore, conv, staging, null, CancellationToken.None);
    Check("fail-wrong-output-kept", r6.Written == 0 && r6.Files.All(f => f.Message.Contains("not what was planned")) && aStore.Load("AMod") is null,
          string.Join("|", r6.Files.Select(f => f.Message)));
    conv.Mode = FakeConverter.Fault.Larger;
    var r6b = await Applier.ApplyAsync(aPlan3, aFolder, aStore, conv, staging, null, CancellationToken.None);
    Check("fail-not-smaller-kept", r6b.Written == 0 && aStore.Load("AMod") is null, string.Join("|", r6b.Files.Select(f => f.Message)));
    conv.Mode = FakeConverter.Fault.None;

    File.SetLastWriteTimeUtc(Path.Combine(aFolder, "t", "a_d.tex"), DateTime.UtcNow.AddMinutes(1)); // touched after the preview
    var r7 = await Applier.ApplyAsync(aPlan3, aFolder, aStore, conv, staging, null, CancellationToken.None);
    Check("fail-changed-since-preview", r7.Files.Single(f => f.Rel == "t/a_d.tex") is { Written: false } f7 && f7.Message.Contains("changed since"), string.Join("|", r7.Files.Select(f => f.Message)));

    // A newer version of the mod over a file with a backup: refused (its backup would restore the old version).
    var bdPath = Path.Combine(aFolder, "t", "b_d.tex");
    Check("b_d-was-written", aStore.Find("AMod", "t/b_d.tex")?.WrittenSha256 is not null);
    File.WriteAllBytes(bdPath, MakeTex(TexFile.B8G8R8A8, 128, 128, 8).Take(80).Concat(Enumerable.Repeat((byte)0x77, (int)TexFile.ChainBytes(TexFile.B8G8R8A8, 128, 128, 0, 8))).ToArray());
    var aPlan6 = Planner.PlanMod(ModScanner.Scan(aMods, "AMod", "A Mod", CancellationToken.None), aConfig);
    var r8 = await Applier.ApplyAsync(aPlan6, aFolder, aStore, conv, staging, null, CancellationToken.None); // b_d has a backup (from r7) and now new content
    Check("refuse-over-newer-version", r8.Files.Single(f => f.Rel == "t/b_d.tex") is { Written: false } f8 && f8.Message.Contains("older version"),
          string.Join("|", r8.Files.Select(f => f.Rel + ": " + f.Message)));

    using (var cts = new CancellationTokenSource())
    {
        cts.Cancel();
        var cancelled = false;
        try { await Applier.ApplyAsync(aPlan6, aFolder, aStore, conv, staging, null, cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Check("cancel-before-start", cancelled);
    }


    // ---- Review fixes (DC-1 .. DC-11) ---------------------------------------------------------------------------
    // A directory link: a symbolic link when the OS allows it, else a junction (no admin rights needed). Null when
    // neither can be made; the tests that need one then say SKIP.
    string? MakeDirLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return "symbolic link";
        }
        catch (Exception)
        {
        }

        try
        {
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "/c", "mklink", "/J", link, target })
                psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            proc.WaitForExit(10_000);
            return Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null ? "junction" : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    void RemoveLink(string link)
    {
        if (new DirectoryInfo(link).LinkTarget is not null)
            Directory.Delete(link); // not recursive: removes the link, never what it points at
    }

    (ModPlan Plan, string Folder, string File, byte[] Orig) FreshMod(string name)
    {
        var folder = Path.Combine(aMods, name);
        Directory.CreateDirectory(Path.Combine(folder, "t"));
        var data = MakeTex(TexFile.B8G8R8A8, 256, 256, 1);
        var file = Path.Combine(folder, "t", "d.tex");
        File.WriteAllBytes(file, data);
        File.WriteAllText(Path.Combine(folder, "default_mod.json"), "{ \"Files\": { \"chara/equipment/e1/texture/v01_c0101e0001_top_d.tex\": \"t\\\\d.tex\" } }");
        var cfg = new Configuration();
        cfg.Normalize();
        return (Planner.PlanMod(ModScanner.Scan(aMods, name, name, CancellationToken.None), cfg), folder, file, data);
    }

    string Lines(RestoreResult r) => string.Join(" | ", r.Errors.Concat(r.Conflicts));

    // DC-1: the chosen folder may hold other programs' data. Backups live in their own sub-folder, and only a
    // manifest DataCompressor wrote (format marker, ModDir = folder name) counts as a backup.
    var chosenDir = Path.Combine(scratch, "UserChosen");
    var foreignDir = Path.Combine(chosenDir, "OtherApp");
    Directory.CreateDirectory(Path.Combine(foreignDir, "files"));
    File.WriteAllText(Path.Combine(foreignDir, "manifest.json"), "{\"Files\":[]}");
    File.WriteAllText(Path.Combine(foreignDir, "files", "data.bin"), "theirs");
    File.WriteAllText(Path.Combine(foreignDir, "files", "upload.partial"), "theirs");
    var userStore = BackupStore.ForChosenFolder(chosenDir);
    Check("dc1-own-subfolder", Path.GetDirectoryName(Path.GetFullPath(userStore.Root)) == Path.GetFullPath(chosenDir), userStore.Root);
    Check("dc1-foreign-not-listed", userStore.List().Count == 0, string.Join(",", userStore.List().Select(b => b.ModDir)));
    var fr1 = userStore.Restore("OtherApp", bMod, false);
    Check("dc1-foreign-restore-refused", fr1.Restored == 0 && fr1.Errors.Count == 1, Lines(fr1));
    userStore.Forget("OtherApp");
    userStore.CleanPartials();
    Check("dc1-foreign-untouched", File.Exists(Path.Combine(foreignDir, "manifest.json")) && File.Exists(Path.Combine(foreignDir, "files", "data.bin")) &&
                                   File.Exists(Path.Combine(foreignDir, "files", "upload.partial")));
    var lookAlike = Path.Combine(userStore.Root, "Look Alike");
    Directory.CreateDirectory(Path.Combine(lookAlike, "files"));
    File.WriteAllText(Path.Combine(lookAlike, "manifest.json"), "{\"Version\":1,\"ModDir\":\"Look Alike\",\"Files\":[]}");
    File.WriteAllText(Path.Combine(lookAlike, "files", "x.partial"), "theirs");
    var misnamed = Path.Combine(userStore.Root, "Misnamed");
    Directory.CreateDirectory(misnamed);
    File.WriteAllText(Path.Combine(misnamed, "manifest.json"), "{\"Format\":\"" + BackupStore.FormatId + "\",\"ModDir\":\"Someone Else\",\"Files\":[]}");
    Check("dc1-unmarked-not-listed", userStore.List().Count == 0, string.Join(",", userStore.List().Select(b => b.ModDir)));
    var fr2 = userStore.Restore("Look Alike", bMod, false);
    var fr3 = userStore.Restore("Misnamed", bMod, false);
    userStore.Forget("Look Alike");
    userStore.Forget("Misnamed");
    userStore.CleanPartials();
    Check("dc1-unmarked-untouched", fr2.Restored == 0 && fr3.Restored == 0 && File.Exists(Path.Combine(lookAlike, "manifest.json")) &&
                                    File.Exists(Path.Combine(lookAlike, "files", "x.partial")) && File.Exists(Path.Combine(misnamed, "manifest.json")));
    File.WriteAllBytes(bFile, orig);
    userStore.EnsureBackup("bmod", "B Mod", bMod, "a/x_d.tex");
    Check("dc1-own-backup-listed", userStore.List() is [{ ModDir: "bmod", Files: 1 }] && userStore.Load("bmod")?.Format == BackupStore.FormatId,
          string.Join(",", userStore.List().Select(b => b.ModDir)));
    var unownedPartial = Path.Combine(userStore.Root, "bmod", "files", "a", "y.tex" + BackupStore.PartialSuffix);
    File.WriteAllBytes(unownedPartial, [1]);
    Check("dc1-unowned-partial-kept", userStore.CleanPartials() == 0 && File.Exists(unownedPartial));
    Check("dc1-own-backup-restores", userStore.Restore("bmod", bMod, false) is { Restored: 1, Complete: true } && userStore.List().Count == 0);
    // The first build's location (pluginConfigs) has manifests without the marker; they are still restorable there.
    var legacyStore = new BackupStore(Path.Combine(scratch, "oldplace", "backups"), legacy: true);
    Directory.CreateDirectory(Path.Combine(legacyStore.Root, "bmod", "files", "a"));
    File.WriteAllBytes(Path.Combine(legacyStore.Root, "bmod", "files", "a", "x_d.tex"), orig);
    File.WriteAllBytes(bFile, [4, 3, 2, 1]);
    File.WriteAllText(Path.Combine(legacyStore.Root, "bmod", "manifest.json"),
        "{\"Version\":1,\"ModDir\":\"bmod\",\"ModName\":\"B Mod\",\"Files\":[{\"Rel\":\"a/x_d.tex\",\"OriginalSize\":" + orig.Length +
        ",\"OriginalSha256\":\"" + AtomicFile.Sha256(Path.Combine(legacyStore.Root, "bmod", "files", "a", "x_d.tex")) + "\",\"WrittenSize\":4,\"WrittenSha256\":\"" + AtomicFile.Sha256(bFile) + "\"}]}");
    Check("dc1-legacy-listed", legacyStore.List() is [{ ModDir: "bmod", Files: 1 }]);
    var lr = legacyStore.Restore("bmod", bMod, false);
    Check("dc1-legacy-restores", lr is { Restored: 1, Complete: true } && File.ReadAllBytes(bFile).SequenceEqual(orig), Lines(lr));

    // DC-2: a step that fails after the mod file was replaced must not report "kept as it was".
    var d2Store = new BackupStore(Path.Combine(scratch, "d2backups"));
    var (d2Plan, d2Folder, d2File, d2Orig) = FreshMod("D2Mod");
    d2Store.BeforeSave = why => { if (why == "written") throw new IOException("disk full (test)"); };
    var d2 = await Applier.ApplyAsync(d2Plan, d2Folder, d2Store, conv, staging, null, CancellationToken.None);
    d2Store.BeforeSave = null;
    var d2Out = d2.Files.Single();
    var d2Changed = !File.ReadAllBytes(d2File).SequenceEqual(d2Orig);
    Check("dc2-outcome-matches-disk", d2Out.Written == d2Changed, $"written={d2Out.Written} changed={d2Changed}: {d2Out.Message}");
    var d2r = d2Store.Restore("D2Mod", d2Folder, force: false);
    Check("dc2-restore-without-force", d2r.Complete && File.ReadAllBytes(d2File).SequenceEqual(d2Orig), Lines(d2r));

    // The reviewer's case: the manifest cannot be written on a second run (read-only file).
    var d2bStore = new BackupStore(Path.Combine(scratch, "d2bbackups"));
    var (d2bPlan, d2bFolder, d2bFile, d2bOrig) = FreshMod("D2bMod");
    Check("dc2b-first-run", (await Applier.ApplyAsync(d2bPlan, d2bFolder, d2bStore, conv, staging, null, CancellationToken.None)).Written == 1);
    var d2bCfg = new Configuration();
    d2bCfg.Normalize();
    d2bCfg.Diffuse = new RolePolicy { Format = TargetFormat.Bc7, MaxSide = 128 };
    var d2bPlan2 = Planner.PlanMod(ModScanner.Scan(aMods, "D2bMod", "D2bMod", CancellationToken.None), d2bCfg);
    var d2bManifest = Path.Combine(d2bStore.Root, "D2bMod", "manifest.json");
    var d2bBefore = AtomicFile.Sha256(d2bFile);
    File.SetAttributes(d2bManifest, FileAttributes.ReadOnly);
    var d2bOut = (await Applier.ApplyAsync(d2bPlan2, d2bFolder, d2bStore, conv, staging, null, CancellationToken.None)).Files.Single();
    File.SetAttributes(d2bManifest, FileAttributes.Normal);
    var d2bChanged = AtomicFile.Sha256(d2bFile) != d2bBefore;
    Check("dc2b-outcome-matches-disk", d2bOut.Written == d2bChanged, $"written={d2bOut.Written} changed={d2bChanged}: {d2bOut.Message}");
    var d2br = d2bStore.Restore("D2bMod", d2bFolder, force: false);
    Check("dc2b-restore-without-force", d2br.Complete && File.ReadAllBytes(d2bFile).SequenceEqual(d2bOrig), Lines(d2br));

    // A bad disk: other bytes come back, with the size and write time unchanged (another program's write changes them).
    void Corrupt(string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        using (var s = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            s.Position = 200;
            s.WriteByte(0xEE);
        }

        File.SetLastWriteTimeUtc(path, time);
    }

    // The written file reads back wrong: the original is put back from the backup, so "kept" is true.
    var d2cStore = new BackupStore(Path.Combine(scratch, "d2cbackups"));
    var (d2cPlan, d2cFolder, d2cFile, d2cOrig) = FreshMod("D2cMod");
    Applier.TestAfterReplace = Corrupt;
    var d2cOut = (await Applier.ApplyAsync(d2cPlan, d2cFolder, d2cStore, conv, staging, null, CancellationToken.None)).Files.Single();
    Applier.TestAfterReplace = null;
    Check("dc2c-mismatch-original-put-back", !d2cOut.Written && File.ReadAllBytes(d2cFile).SequenceEqual(d2cOrig), d2cOut.Message);

    // A corrupted backup must never replace the bytes currently in the mod.
    var corruptStore = new BackupStore(Path.Combine(scratch, "b069backups"));
    var (corruptPlan, corruptFolder, corruptFile, _) = FreshMod("B069Mod");
    byte[]? beforeRollback = null;
    Applier.TestAfterReplace = path =>
    {
        Corrupt(path);
        beforeRollback = File.ReadAllBytes(path);
        File.WriteAllBytes(Path.Combine(corruptStore.Root, "B069Mod", "files", "t", "d.tex"), [0x01, 0x02]);
    };
    var corruptResult = (await Applier.ApplyAsync(corruptPlan, corruptFolder, corruptStore, conv, staging, null, CancellationToken.None)).Files.Single();
    Applier.TestAfterReplace = null;
    Check("b069-corrupt-backup-preserves-current", corruptResult.NeedsRestore && beforeRollback is not null && File.ReadAllBytes(corruptFile).SequenceEqual(beforeRollback), corruptResult.Message);

    // ---- Another program writes the mod file at the same moment -----------------------------------------------------
    // Whatever the other program managed to write must be what the mod holds afterwards.
    {
        var newer = MakeTex(TexFile.B8G8R8A8, 256, 256, 1);
        newer.AsSpan(80).Fill(0x77);
        string? Attempt(Action write) { try { write(); return null; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.GetType().Name; } }
        // A mod installer that writes a new file and renames it over the old one (works past a handle that shares delete).
        void SwapInNewer(string path)
        {
            var side = path + ".installer";
            File.WriteAllBytes(side, newer);
            File.Replace(side, path, null);
        }

        string[] Stray(string folder) => Directory.EnumerateFiles(folder, "*.dcomp-*", SearchOption.AllDirectories).ToArray();
        var raceStore = new BackupStore(Path.Combine(scratch, "racebackups"));

        // Between the "unchanged" check and the replace (the finding's interval): written in place.
        var (race1Plan, race1Folder, race1File, race1Orig) = FreshMod("Race1Mod");
        raceStore.BeforeSave = why => { if (why == "pending") File.WriteAllBytes(race1File, newer); };
        var race1 = (await Applier.ApplyAsync(race1Plan, race1Folder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
        raceStore.BeforeSave = null;
        Check("race-apply-newer-kept", File.ReadAllBytes(race1File).SequenceEqual(newer) && !race1.Written && !race1.NeedsRestore, $"written={race1.Written}: {race1.Message}");
        Check("race-apply-newer-no-strays", Stray(race1Folder).Length == 0, string.Join(",", Stray(race1Folder)));

        // After the last check: an in-place write is refused by Windows (or, if it got through, survives).
        var (race2Plan, race2Folder, race2File, race2Orig) = FreshMod("Race2Mod");
        string? race2Write = "not run";
        AtomicFile.TestBeforeSwap = path => { AtomicFile.TestBeforeSwap = null; race2Write = Attempt(() => File.WriteAllBytes(path, newer)); };
        var race2 = (await Applier.ApplyAsync(race2Plan, race2Folder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
        Check("race-apply-writer-locked-out", race2Write is not null and not "not run" && race2.Written, $"writer={race2Write ?? "succeeded"} written={race2.Written}: {race2.Message}");
        Check("race-apply-backup-is-what-was-replaced", File.ReadAllBytes(raceStore.BackupPath("Race2Mod", "t/d.tex")).SequenceEqual(race2Orig));

        // After the last check: a rename over it, or a delete, is refused as well.
        foreach (var way in new[] { "rename", "move", "delete" })
        {
            var (race3Plan, race3Folder, race3File, _) = FreshMod("Race3Mod" + way);
            string? race3Write = "not run";
            AtomicFile.TestBeforeSwap = path =>
            {
                AtomicFile.TestBeforeSwap = null;
                race3Write = Attempt(() =>
                {
                    if (way == "rename") SwapInNewer(path);
                    else if (way == "delete") File.Delete(path);
                    else { File.WriteAllBytes(path + ".installer", newer); File.Move(path + ".installer", path, overwrite: true); }
                });
            };
            var race3 = (await Applier.ApplyAsync(race3Plan, race3Folder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
            Check($"race-apply-{way}-locked-out", race3Write is not null and not "not run" && race3.Written && Stray(race3Folder).Length == 0,
                  $"writer={race3Write ?? "succeeded"} written={race3.Written}: {race3.Message}");
        }

        // While the old file is aside and the new one not in yet: another program creates the file. It wins.
        var (race8Plan, race8Folder, race8File, _) = FreshMod("Race8Mod");
        AtomicFile.TestMidSwap = (_, path) => { AtomicFile.TestMidSwap = null; File.WriteAllBytes(path, newer); };
        var race8 = (await Applier.ApplyAsync(race8Plan, race8Folder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
        AtomicFile.TestMidSwap = null;
        Check("race-mid-swap-newer-kept", File.ReadAllBytes(race8File).SequenceEqual(newer) && !race8.Written && !race8.NeedsRestore && Stray(race8Folder).Length == 0,
              $"written={race8.Written}: {race8.Message} {string.Join(",", Stray(race8Folder))}");

        // The new file cannot go in at all: the old one goes back, with nothing left beside it.
        var (race9Plan, race9Folder, race9File, race9Orig) = FreshMod("Race9Mod");
        var midSwaps = 0;
        AtomicFile.TestMidSwap = (temp, _) => { midSwaps++; File.Delete(temp); };
        var race9 = (await Applier.ApplyAsync(race9Plan, race9Folder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
        AtomicFile.TestMidSwap = null;
        Check("race-mid-swap-failure-old-put-back", midSwaps > 0 && !race9.Written && File.ReadAllBytes(race9File).SequenceEqual(race9Orig) && Stray(race9Folder).Length == 0, race9.Message);

        // Right after the replace, before the check that reads it back: the newer file is not "repaired" with the old original.
        var (race4Plan, race4Folder, race4File, _) = FreshMod("Race4Mod");
        Applier.TestAfterReplace = path => File.WriteAllBytes(path, newer);
        var race4 = (await Applier.ApplyAsync(race4Plan, race4Folder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
        Applier.TestAfterReplace = null;
        Check("race-after-replace-newer-kept", File.ReadAllBytes(race4File).SequenceEqual(newer) && !race4.Written, $"written={race4.Written}: {race4.Message}");

        // Restore, same two ways, with and without force.
        foreach (var force in new[] { false, true })
        {
            var (race5Plan, race5Folder, race5File, _) = FreshMod("Race5Mod" + force);
            Check($"race-restore-setup-{force}", (await Applier.ApplyAsync(race5Plan, race5Folder, raceStore, conv, staging, null, CancellationToken.None)).Written == 1);
            string? race5Write = "not run";
            AtomicFile.TestBeforeSwap = path => race5Write = Attempt(() => SwapInNewer(path));
            AtomicFile.TestMidSwap = (_, path) => { AtomicFile.TestMidSwap = null; File.WriteAllBytes(path, newer); };
            var race5 = raceStore.Restore("Race5Mod" + force, race5Folder, force);
            AtomicFile.TestBeforeSwap = null;
            AtomicFile.TestMidSwap = null;
            Check($"race-restore-writer-locked-out-{force}", race5Write is not null and not "not run", race5Write ?? "succeeded");
            Check($"race-restore-newer-kept-{force}", File.ReadAllBytes(race5File).SequenceEqual(newer) && race5.Restored == 0 && race5.Conflicts.Count == 1, $"{race5.Restored} {Lines(race5)}");
            Check($"race-restore-backup-kept-{force}", File.Exists(raceStore.BackupPath("Race5Mod" + force, "t/d.tex")));
        }

        // Restore of a file that was missing at the check and exists at the write.
        var (race6Plan, race6Folder, race6File, _) = FreshMod("Race6Mod");
        Check("race-restore-missing-setup", (await Applier.ApplyAsync(race6Plan, race6Folder, raceStore, conv, staging, null, CancellationToken.None)).Written == 1);
        File.Delete(race6File);
        AtomicFile.TestBeforeSwap = path => { AtomicFile.TestBeforeSwap = null; File.WriteAllBytes(path, newer); };
        var race6 = raceStore.Restore("Race6Mod", race6Folder, false);
        AtomicFile.TestBeforeSwap = null;
        Check("race-restore-missing-newer-kept", File.ReadAllBytes(race6File).SequenceEqual(newer) && race6.Restored == 0, $"{race6.Restored} {Lines(race6)}");

        // A file another program holds open without sharing: kept, and nothing is left beside it.
        var (race7Plan, race7Folder, race7File, race7Orig) = FreshMod("Race7Mod");
        FileOutcome race7;
        using (new FileStream(race7File, FileMode.Open, FileAccess.Read, FileShare.Read))
            race7 = (await Applier.ApplyAsync(race7Plan, race7Folder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
        Check("race-held-original-kept", !race7.Written && File.ReadAllBytes(race7File).SequenceEqual(race7Orig) && Stray(race7Folder).Length == 0, race7.Message);

        // A read-only mod file is refused, as it always was: its old version could not be deleted after a swap.
        var (roPlan, roFolder, roFile, roOrig) = FreshMod("ReadOnlyMod");
        File.SetAttributes(roFile, FileAttributes.ReadOnly);
        var ro = (await Applier.ApplyAsync(roPlan, roFolder, raceStore, conv, staging, null, CancellationToken.None)).Files.Single();
        Check("race-read-only-kept", !ro.Written && File.ReadAllBytes(roFile).SequenceEqual(roOrig) && Stray(roFolder).Length == 0, $"written={ro.Written}: {ro.Message} {string.Join(",", Stray(roFolder))}");
        foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(roFile)!))
            File.SetAttributes(f, FileAttributes.Normal);

        // Long paths, and a mod folder reached over a share.
        var deep = Path.Combine(scratch, new string('l', 120), new string('m', 120), "d.tex");
        Directory.CreateDirectory(Path.GetDirectoryName(deep)!);
        File.WriteAllBytes(deep, race7Orig);
        var newerFile = Path.Combine(scratch, "newer.tex");
        File.WriteAllBytes(newerFile, newer);
        AtomicFile.SwapIn(newerFile, deep, AtomicFile.Sha256(newerFile), AtomicFile.Sha256(race7File));
        Check("swap-long-path", deep.Length > 260 && File.ReadAllBytes(deep).SequenceEqual(newer), deep.Length.ToString());
        var viaShare = $@"\\localhost\{race7File[0]}$\{Path.GetFullPath(race7File)[3..]}";
        if (File.Exists(viaShare))
        {
            AtomicFile.SwapIn(newerFile, viaShare, AtomicFile.Sha256(newerFile), AtomicFile.Sha256(race7File));
            Check("swap-over-share", File.ReadAllBytes(race7File).SequenceEqual(newer) && Stray(race7Folder).Length == 0);
        }
        else
        {
            Console.WriteLine("  SKIP swap-over-share: \\\\localhost admin share not reachable");
        }

        // Many swaps against a writer that comes in at any moment, three ways: whenever its write succeeded, the mod
        // file must hold the newer bytes afterwards (it wrote either before, during or after ours).
        var stressFile = Path.Combine(scratch, "stress.tex");
        var stressNew = Path.Combine(scratch, "stress-new.tex");
        var ourBytes = Enumerable.Repeat((byte)0x11, 200_000).ToArray();
        var oldBytes = Enumerable.Repeat((byte)0x22, 300_000).ToArray();
        File.WriteAllBytes(stressNew, ourBytes);
        var ourHash = AtomicFile.Sha256(stressNew);
        var oldHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(oldBytes));
        int lost = 0, neither = 0, wins = 0, refused = 0, changed = 0, aside = 0;
        var random = new Random(14);
        for (var n = 0; n < 300; n++)
        {
            File.WriteAllBytes(stressFile, oldBytes);
            var delay = random.Next(0, 6000);
            var way = n % 3;
            var writer = Task.Run(() =>
            {
                var until = Stopwatch.GetTimestamp() + delay * Stopwatch.Frequency / 1_000_000;
                while (Stopwatch.GetTimestamp() < until) { }
                return Attempt(() =>
                {
                    if (way == 0) File.WriteAllBytes(stressFile, newer);
                    else if (way == 1) SwapInNewer(stressFile);
                    else { File.Delete(stressFile); File.WriteAllBytes(stressFile, newer); }
                });
            });
            try { AtomicFile.SwapIn(stressNew, stressFile, ourHash, oldHash); }
            catch (TargetChangedException) { changed++; }
            catch (OldFileAsideException) { aside++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused++; }
            var wrote = writer.Result is null;
            var end = File.Exists(stressFile) ? File.ReadAllBytes(stressFile) : null;
            if (wrote) wins++;
            if (end is null) neither++;
            else if (wrote && !end.AsSpan().SequenceEqual(newer)) lost++;
            else if (!wrote && !end.AsSpan().SequenceEqual(ourBytes) && !end.AsSpan().SequenceEqual(oldBytes) && !end.AsSpan().SequenceEqual(newer)) lost++;
        }

        Console.WriteLine($"  swap stress: 300 runs, other program wrote {wins}, seen by the swap {changed}, swap gave up {refused}, kept aside {aside}, lost {lost}, missing {neither}");
        Check("race-stress-nothing-lost", lost == 0 && aside == 0 && neither == 0, $"lost {lost}, aside {aside}, missing {neither}");

        // A crash between the two steps of a swap: only the aside file is left. The next start moves it back.
        string AsideName(string path) => path + "." + Guid.NewGuid().ToString("N") + AtomicFile.AsideSuffix;
        var (cPlan, cFolder, cFile, cOrig) = FreshMod("CrashMod");
        Check("crash-setup", (await Applier.ApplyAsync(cPlan, cFolder, raceStore, conv, staging, null, CancellationToken.None)).Written == 1);
        var cOurs = File.ReadAllBytes(cFile);
        var cAside = AsideName(cFile);
        File.Move(cFile, cAside);
        using (new FileStream(cAside, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            Check("crash-running-swap-left-alone", raceStore.RecoverSwaps("CrashMod", cFolder) == 0 && File.Exists(cAside));
        Check("crash-moved-back", raceStore.RecoverSwaps("CrashMod", cFolder) == 1 && File.ReadAllBytes(cFile).SequenceEqual(cOurs) && !File.Exists(cAside));
        File.WriteAllBytes(cAside, cOrig);
        var cForeign = AsideName(cFile);
        File.WriteAllBytes(cForeign, newer);
        Check("crash-fresh-kept", raceStore.RecoverSwaps("CrashMod", cFolder) == 0 && File.Exists(cAside));
        File.SetLastWriteTimeUtc(cFile, DateTime.UtcNow - AtomicFile.LeftoverAge - TimeSpan.FromMinutes(1));
        Check("crash-known-removed-unknown-kept", raceStore.RecoverSwaps("CrashMod", cFolder) == 1 && !File.Exists(cAside) && File.Exists(cForeign));
    }

    // DC-3: a restore that stopped after putting a file back and deleting its backup copy, before the index was saved.
    var d3Store = new BackupStore(Path.Combine(scratch, "d3backups"));
    var (d3Plan, d3Folder, d3File, d3Orig) = FreshMod("D3Mod");
    Check("dc3-written", (await Applier.ApplyAsync(d3Plan, d3Folder, d3Store, conv, staging, null, CancellationToken.None)).Written == 1);
    File.WriteAllBytes(d3File, d3Orig);
    File.Delete(Path.Combine(d3Store.Root, "D3Mod", "files", "t", "d.tex"));
    var d3r = d3Store.Restore("D3Mod", d3Folder, false);
    Check("dc3-restore-resumes", d3r.Complete && d3Store.List().Count == 0, Lines(d3r));

    // DC-4: an unreadable manifest is reported, never thrown, and left in place.
    var d4Store = new BackupStore(Path.Combine(scratch, "d4backups"));
    Directory.CreateDirectory(Path.Combine(d4Store.Root, "Broken"));
    File.WriteAllText(Path.Combine(d4Store.Root, "Broken", "manifest.json"), "{ not json");
    RestoreResult? d4 = null;
    string d4Threw = "";
    try { d4 = d4Store.Restore("Broken", Path.Combine(aMods, "Broken"), false); }
    catch (Exception ex) { d4Threw = ex.GetType().Name + ": " + ex.Message; }
    Check("dc4-unreadable-manifest-reported", d4Threw == "" && d4!.Errors.Count == 1 && d4.Errors[0].Contains("unreadable"), d4Threw + (d4 is null ? "" : Lines(d4)));
    Check("dc4-unreadable-manifest-kept", File.Exists(Path.Combine(d4Store.Root, "Broken", "manifest.json")) && d4Store.List() is [{ ModDir: "Broken" }]);

    // DC-5: a junction or symbolic link inside a mod must never let a write land outside the mod folder.
    var outside = Path.Combine(scratch, "outside");
    Directory.CreateDirectory(outside);
    var probeLink = Path.Combine(scratch, "probe-link");
    var linkKind = MakeDirLink(probeLink, outside);
    if (linkKind is null)
    {
        Console.WriteLine("  SKIP dc5/dc6-link checks: this OS refused to create both a symbolic link and a junction");
    }
    else
    {
        RemoveLink(probeLink);
        Console.WriteLine($"  links made as: {linkKind}");
        var outsideTex = Path.Combine(outside, "d.tex");

        // Scan: a texture reached through a link is not planned.
        var (_, l5aFolder, _, l5aOrig) = FreshMod("L5aMod");
        Directory.Delete(Path.Combine(l5aFolder, "t"), true);
        File.WriteAllBytes(outsideTex, l5aOrig);
        MakeDirLink(Path.Combine(l5aFolder, "t"), outside);
        var l5aScan = ModScanner.Scan(aMods, "L5aMod", "L5aMod", CancellationToken.None);
        Check("dc5-scan-skips-linked", l5aScan.Textures.Count == 0 && l5aScan.Problems.Any(p => p.Contains("link")), string.Join(" | ", l5aScan.Problems));
        RemoveLink(Path.Combine(l5aFolder, "t"));

        // Apply: the folder became a link after the preview (same size and time, so "unchanged" passes).
        var l5Store = new BackupStore(Path.Combine(scratch, "l5backups"));
        var (l5bPlan, l5bFolder, l5bFile, l5bOrig) = FreshMod("L5bMod");
        File.WriteAllBytes(outsideTex, l5bOrig);
        File.SetLastWriteTimeUtc(outsideTex, File.GetLastWriteTimeUtc(l5bFile));
        Directory.Move(Path.Combine(l5bFolder, "t"), Path.Combine(l5bFolder, "t-real"));
        MakeDirLink(Path.Combine(l5bFolder, "t"), outside);
        var l5bOut = (await Applier.ApplyAsync(l5bPlan, l5bFolder, l5Store, conv, staging, null, CancellationToken.None)).Files.Single();
        Check("dc5-apply-refuses-linked", !l5bOut.Written && File.ReadAllBytes(outsideTex).SequenceEqual(l5bOrig) && l5Store.Load("L5bMod") is null, l5bOut.Message);
        RemoveLink(Path.Combine(l5bFolder, "t"));

        // Restore: the folder became a link after the mod was compressed; the file behind it holds our output.
        var (l5cPlan, l5cFolder, l5cFile, _) = FreshMod("L5cMod");
        Check("dc5-restore-setup", (await Applier.ApplyAsync(l5cPlan, l5cFolder, l5Store, conv, staging, null, CancellationToken.None)).Written == 1);
        File.Copy(l5cFile, outsideTex, overwrite: true);
        var ours = File.ReadAllBytes(outsideTex);
        Directory.Move(Path.Combine(l5cFolder, "t"), Path.Combine(l5cFolder, "t-real"));
        MakeDirLink(Path.Combine(l5cFolder, "t"), outside);
        var l5cr = l5Store.Restore("L5cMod", l5cFolder, force: true);
        Check("dc5-restore-refuses-linked", l5cr.Restored == 0 && l5cr.Errors.Any(e => e.Contains("link")) && File.ReadAllBytes(outsideTex).SequenceEqual(ours), Lines(l5cr));
        RemoveLink(Path.Combine(l5cFolder, "t"));

        // The mod folder itself is a junction to a folder elsewhere that holds a valid mod.
        string? MakeJunction(string link, string target)
        {
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "/c", "mklink", "/J", link, target })
                psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            var output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            return new DirectoryInfo(link) is { Exists: true, LinkTarget: not null } ? null : output;
        }

        var rootStore = new BackupStore(Path.Combine(scratch, "rootlinkbackups"));
        var (rlPlan, rlFolder, _, rlOrig) = FreshMod("RootLinkMod");
        var rlReal = Path.Combine(outside, "RootLinkReal");
        Directory.Move(rlFolder, rlReal);
        var rlRealFile = Path.Combine(rlReal, "t", "d.tex");
        var rlError = MakeJunction(rlFolder, rlReal);
        Check("root-link-made", rlError is null, rlError ?? "");
        var rlScan = ModScanner.Scan(aMods, "RootLinkMod", "RootLinkMod", CancellationToken.None);
        Check("root-link-scan-skipped-with-reason", rlScan.Textures.Count == 0 && rlScan.Problems.Any(p => p.Contains("junction")), $"{rlScan.Textures.Count} textures; {string.Join(" | ", rlScan.Problems)}");
        // Linked after the preview: same size and time, so only the link check can stop it.
        var rlOut = (await Applier.ApplyAsync(rlPlan, rlFolder, rootStore, conv, staging, null, CancellationToken.None)).Files.Single();
        Check("root-link-apply-refused", !rlOut.Written && rlOut.Message.Contains("junction") && File.ReadAllBytes(rlRealFile).SequenceEqual(rlOrig), rlOut.Message);
        var rlBackupThrew = "";
        try { rootStore.EnsureBackup("RootLinkMod", "RootLinkMod", rlFolder, "t/d.tex"); }
        catch (IOException ex) { rlBackupThrew = ex.Message; }
        Check("root-link-backup-refused", rlBackupThrew.Contains("junction") && rootStore.Load("RootLinkMod") is null, rlBackupThrew);
        RemoveLink(rlFolder);

        // Linked after it was compressed: restore must not write through the link, nor the clean-up delete through it.
        var (rl2Plan, rl2Folder, _, _) = FreshMod("RootLink2Mod");
        Check("root-link-restore-setup", (await Applier.ApplyAsync(rl2Plan, rl2Folder, rootStore, conv, staging, null, CancellationToken.None)).Written == 1);
        var rl2Real = Path.Combine(outside, "RootLink2Real");
        Directory.Move(rl2Folder, rl2Real);
        var rl2File = Path.Combine(rl2Real, "t", "d.tex");
        var rl2Ours = File.ReadAllBytes(rl2File);
        var rl2Temp = Path.Combine(rl2Real, "t", "x.tex." + new string('0', 32) + AtomicFile.TempSuffix);
        File.WriteAllBytes(rl2Temp, [1]);
        File.SetLastWriteTimeUtc(rl2Temp, DateTime.UtcNow.AddDays(-1));
        var rl2Error = MakeJunction(rl2Folder, rl2Real);
        Check("root-link-restore-link-made", rl2Error is null, rl2Error ?? "");
        var rl2r = rootStore.Restore("RootLink2Mod", rl2Folder, force: true);
        Check("root-link-restore-refused", rl2r.Restored == 0 && rl2r.Errors.Any(e => e.Contains("junction")) && File.ReadAllBytes(rl2File).SequenceEqual(rl2Ours), $"{rl2r.Restored} {Lines(rl2r)}");
        Check("root-link-clean-up-refused", Applier.CleanTemps(rl2Folder) == 0 && File.Exists(rl2Temp));
        var rl2Aside = rl2File + "." + new string('0', 32) + AtomicFile.AsideSuffix;
        File.Move(rl2File, rl2Aside);
        Check("root-link-recover-refused", rootStore.RecoverSwaps("RootLink2Mod", rl2Folder) == 0 && File.Exists(rl2Aside));
        RemoveLink(rl2Folder);

        // Penumbra's own mod directory may be a junction (the user chose it): everything works through it.
        var rootLink = Path.Combine(scratch, "PenumbraRootLink");
        var rootError = MakeJunction(rootLink, aMods);
        Check("penumbra-root-link-made", rootError is null, rootError ?? "");
        var (_, _, rl3File, rl3Orig) = FreshMod("RootLink3Mod");
        var rl3Cfg = new Configuration();
        rl3Cfg.Normalize();
        var rl3Plan = Planner.PlanMod(ModScanner.Scan(rootLink, "RootLink3Mod", "RootLink3Mod", CancellationToken.None), rl3Cfg);
        var rl3Folder = Path.Combine(rootLink, "RootLink3Mod");
        var rl3Out = await Applier.ApplyAsync(rl3Plan, rl3Folder, rootStore, conv, staging, null, CancellationToken.None);
        Check("penumbra-root-link-apply-works", rl3Plan.ChangeCount == 1 && rl3Out.Written == 1, string.Join(" | ", rl3Out.Files.Select(f => f.Message)));
        var rl3r = rootStore.Restore("RootLink3Mod", rl3Folder, force: false);
        Check("penumbra-root-link-restore-works", rl3r is { Restored: 1, Complete: true } && File.ReadAllBytes(rl3File).SequenceEqual(rl3Orig), Lines(rl3r));
        RemoveLink(rootLink);
    }

    // DC-6: containment checks see through drive roots, \\?\ spellings, links, 8.3 names and UNC admin shares.
    Check("dc6-drive-root-inside", BackupFolder.IsInside(@"E:\Backups", @"E:\") && BackupFolder.IsInside(@"E:\", @"E:\") && !BackupFolder.IsInside(@"F:\x", @"E:\"));
    Check("dc6-drive-root-place", BackupFolder.CheckPlace(@"E:\Backups", [("the game folder", @"E:\")]) is not null);
    Directory.CreateDirectory(fakeMods);
    Directory.CreateDirectory(fakeGame);
    Check("dc6-long-prefix", Place(@"\\?\" + Path.Combine(fakeMods, "b")) is not null, Place(@"\\?\" + Path.Combine(fakeMods, "b")) ?? "accepted");
    var modsLink = Path.Combine(scratch, "ModsLink");
    if (MakeDirLink(modsLink, fakeMods) is not null)
    {
        Check("dc6-link-into-mods", Place(Path.Combine(modsLink, "b")) is not null, Place(Path.Combine(modsLink, "b")) ?? "accepted");
        RemoveLink(modsLink);
    }

    var shortGame = TestNative.ShortPath(fakeGame);
    if (shortGame is not null && !string.Equals(shortGame, fakeGame, StringComparison.OrdinalIgnoreCase))
        Check("dc6-short-name", Place(Path.Combine(shortGame, "x")) is not null, $"{shortGame}: {Place(Path.Combine(shortGame, "x")) ?? "accepted"}");
    else
        Console.WriteLine("  SKIP dc6-short-name: this volume gives no 8.3 name for the test folder");

    var full = Path.GetFullPath(scratch);
    var uncScratch = full.Length > 3 && full[1] == ':' ? $@"\\localhost\{full[0]}$\{full[3..]}" : null;
    var uncOk = uncScratch is not null && Directory.Exists(uncScratch);
    if (uncOk)
        Check("dc6-unc-admin-share", Place(Path.Combine(uncScratch!, "XIVMods", "b")) is not null, Place(Path.Combine(uncScratch!, "XIVMods", "b")) ?? "accepted");
    else
        Console.WriteLine("  SKIP dc6-unc-admin-share / dc7-unc: \\\\localhost admin share not reachable");
    Check("dc6-outside-still-ok", Place(Path.Combine(scratch, "DCBackups2")) is null && Place(fakeMods + "2") is null, Place(Path.Combine(scratch, "DCBackups2")) ?? "");

    // DC-7: free space is read for the folder itself (UNC paths, links to other drives), and failure is not "0 free".
    if (uncOk)
    {
        var uf = DiskSpace.FreeBytes(uncScratch!, out var ue);
        Check("dc7-unc-free-space", uf > 0, ue ?? $"{uf}");
    }

    Check("dc7-unreadable-is-unknown", DiskSpace.FreeBytes(Path.Combine(aFile, "sub"), out var de) is null && de is not null, $"{de}");
    var otherDrive = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed).Select(d => d.RootDirectory.FullName)
                              .FirstOrDefault(r => !string.Equals(Path.GetPathRoot(full), r, StringComparison.OrdinalIgnoreCase));
    var driveLink = Path.Combine(scratch, "OtherDrive");
    if (otherDrive is not null && MakeDirLink(driveLink, otherDrive) is not null)
    {
        try
        {
            var viaLink = DiskSpace.FreeBytes(driveLink, out var le) ?? -1;
            var direct = new DriveInfo(otherDrive).AvailableFreeSpace;
            var here = new DriveInfo(Path.GetPathRoot(full)!).AvailableFreeSpace;
            if (Math.Abs(direct - here) > 1L << 30)
                Check("dc7-link-to-other-drive", Math.Abs(viaLink - direct) < 256L << 20, $"{le} via link {viaLink}, {otherDrive} {direct}, here {here}");
            else
                Console.WriteLine("  SKIP dc7-link-to-other-drive: both drives have about the same free space");
        }
        finally
        {
            RemoveLink(driveLink);
        }
    }
    else
    {
        Console.WriteLine("  SKIP dc7-link-to-other-drive: no second fixed drive, or no link");
    }

    // DC-8: a backup folder that cannot be found or read is not "empty"; changing it needs an explicit override.
    var goneChosen = Path.Combine(scratch, "unplugged-drive", "Backups");
    var gone = BackupFolder.Survey(goneChosen, BackupStore.ForChosenFolder(goneChosen));
    Check("dc8-missing-folder-refused", BackupFolder.CanChange(gone.Count, gone.Problem, force: false)?.Contains("cannot be found") == true,
          BackupFolder.CanChange(gone.Count, gone.Problem, force: false) ?? "allowed");
    Check("dc8-missing-folder-override", BackupFolder.CanChange(gone.Count, gone.Problem, force: true) is null);
    Check("dc8-backups-never-overridden", BackupFolder.CanChange(2, null, force: true) is not null && BackupFolder.CanChange(1, "x", force: true) is not null);
    Check("dc8-no-folder-ok", BackupFolder.Survey(null, null) is (0, null));
    var emptyChosen = Path.Combine(scratch, "EmptyChosen");
    Directory.CreateDirectory(emptyChosen);
    var empty = BackupFolder.Survey(emptyChosen, BackupStore.ForChosenFolder(emptyChosen));
    Check("dc8-empty-folder-ok", empty is (0, null) && BackupFolder.CanChange(empty.Count, empty.Problem, force: false) is null);

    // DC-10: Dispose on the framework thread never waits for a job that is waiting for the framework thread, and
    // the job's token stays usable until the job ends.
    var frameQueue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
    Task OnTick(Action a)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        frameQueue.Enqueue(() => { a(); tcs.TrySetResult(); });
        return tcs.Task;
    }

    var runner = new JobRunner();
    var jobSaw = "";
    var jobEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    runner.Start(async ct =>
    {
        try
        {
            await OnTick(() => { });
            SpinWait.SpinUntil(() => ct.IsCancellationRequested, 3000);
            try { _ = ct.WaitHandle; jobSaw = ct.IsCancellationRequested ? "cancelled" : "running"; }
            catch (ObjectDisposedException) { jobSaw = "disposed"; }
        }
        finally
        {
            jobEnded.TrySetResult();
        }
    });
    await Task.Delay(100);
    var sw = Stopwatch.StartNew();
    runner.Dispose();
    sw.Stop();
    Check("dc10-dispose-does-not-block", sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");
    while (frameQueue.TryDequeue(out var queued))
        queued();
    await jobEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
    Check("dc10-token-alive-until-job-ends", jobSaw == "cancelled", jobSaw);
    Check("dc10-no-job-after-dispose", !runner.Start(_ => Task.CompletedTask));

    // DC-11: Automatic waits until the new mod's folder stops changing, and gives up (asks) if it never does.
    var settling = Path.Combine(scratch, "settling");
    Directory.CreateDirectory(settling);
    File.WriteAllText(Path.Combine(settling, "a.txt"), "1");
    var busyDelays = 0;
    var busyStable = await FolderWatch.WaitUntilStableAsync(settling, TimeSpan.FromSeconds(5), 2, 6, (_, _) =>
    {
        busyDelays++;
        File.WriteAllText(Path.Combine(settling, $"f{busyDelays}.txt"), "x");
        return Task.CompletedTask;
    }, CancellationToken.None);
    Check("dc11-changing-folder-not-stable", !busyStable && busyDelays == 6, $"{busyStable} after {busyDelays}");
    var growDelays = 0;
    var growStable = await FolderWatch.WaitUntilStableAsync(settling, TimeSpan.FromSeconds(5), 2, 4, (_, _) =>
    {
        growDelays++;
        File.AppendAllText(Path.Combine(settling, "a.txt"), "more");
        return Task.CompletedTask;
    }, CancellationToken.None);
    Check("dc11-growing-file-not-stable", !growStable, $"{growStable} after {growDelays}");
    var quietDelays = 0;
    var quietStable = await FolderWatch.WaitUntilStableAsync(settling, TimeSpan.FromSeconds(5), 2, 6, (_, _) => { quietDelays++; return Task.CompletedTask; }, CancellationToken.None);
    Check("dc11-quiet-folder-stable", quietStable && quietDelays == 2, $"{quietStable} after {quietDelays}");
    var lateDelays = 0;
    var lateStable = await FolderWatch.WaitUntilStableAsync(settling, TimeSpan.FromSeconds(5), 2, 8, (_, _) =>
    {
        if (++lateDelays <= 3)
            File.WriteAllText(Path.Combine(settling, $"late{lateDelays}.txt"), "x");
        return Task.CompletedTask;
    }, CancellationToken.None);
    Check("dc11-settles-after-copy", lateStable && lateDelays == 5, $"{lateStable} after {lateDelays}");

    // ---- Optional: real .tex copies (never committed) -------------------------------------------------------------
    var realAt = Array.IndexOf(args, "--real");
    if (realAt >= 0 && realAt + 1 < args.Length && Directory.Exists(args[realAt + 1]))
    {
        var n = 0;
        foreach (var file in Directory.EnumerateFiles(args[realAt + 1], "*.tex"))
        {
            n++;
            var bytes = File.ReadAllBytes(file);
            var info = TexFile.ReadInfo(file, out var err);
            var name = Path.GetFileName(file);
            Check($"real-parse {name}", info is not null, err ?? "");
            if (info is null) continue;
            Console.WriteLine($"  {name}: {TexFile.FormatName(info.Format)} {info.Width}x{info.Height} mips {info.MipCount} (usable {info.UsableMips}) flag {info.MipFlag} array {info.ArraySize} " +
                              $"lod {string.Join(",", info.LodOffsets)} size {bytes.Length} dataEnd {info.DataEnd}");
            // Some writers also store the end of the data in the slot after the last level; compare up to the last level.
            var upTo = 28 + 4 * info.MipCount;
            Check($"real-header-rebuild {name}", !info.IsRegular ||
                  TexFile.BuildHeader(info.Attribute, info.Format, info.Width, info.Height, info.MipCount, info.MipFlag, info.ArraySize, info.LodOffsets)
                         .AsSpan(0, upTo).SequenceEqual(bytes.AsSpan(0, upTo)));
            if (info.IsRegular && info.UsableMips > 1)
            {
                using var ms = new MemoryStream();
                TexFile.WriteWithoutTopMips(file, info, 1, ms);
                var d = ms.ToArray();
                var di = TexFile.Parse(d.AsSpan(0, 80), d.Length, out _)!;
                Check($"real-drop {name}", di.Width == Math.Max(1, info.Width >> 1) && di.IsRegular &&
                      d.AsSpan(80).SequenceEqual(bytes.AsSpan((int)info.SurfaceOffsets[1], (int)(info.DataEnd - info.SurfaceOffsets[1]))));
            }
        }

        Console.WriteLine($"  real files: {n}");
    }

    // ---- Leftovers of an interrupted run --------------------------------------------------------------------------
    // Only DataCompressor's own names are removed (<name>.<32 hex>.dcomp-new / .partial, and <32 hex> staging job
    // folders), never a file by its extension alone; anything changed in the last LeftoverAge may belong to a job still
    // running in another game client and is kept; links are never followed.
    {
        var aged = DateTime.UtcNow - AtomicFile.LeftoverAge - TimeSpan.FromMinutes(5);
        string Owned(string name, string suffix) => name + "." + Guid.NewGuid().ToString("N") + suffix;
        string Touch(string path, bool old = true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [7]);
            if (old) File.SetLastWriteTimeUtc(path, aged);
            return path;
        }

        var hex0 = new string('0', 32);
        Check("lo-name-owned", AtomicFile.IsOwnedLeftover("a_d.tex." + hex0 + AtomicFile.TempSuffix, AtomicFile.TempSuffix));
        Check("lo-name-rules", !AtomicFile.IsOwnedLeftover("a_d.tex" + AtomicFile.TempSuffix, AtomicFile.TempSuffix) &&
                               !AtomicFile.IsOwnedLeftover("." + hex0 + AtomicFile.TempSuffix, AtomicFile.TempSuffix) &&
                               !AtomicFile.IsOwnedLeftover("a." + new string('0', 31) + AtomicFile.TempSuffix, AtomicFile.TempSuffix) &&
                               !AtomicFile.IsOwnedLeftover("a." + new string('A', 32) + AtomicFile.TempSuffix, AtomicFile.TempSuffix) &&
                               !AtomicFile.IsOwnedLeftover("a." + new string('g', 32) + AtomicFile.TempSuffix, AtomicFile.TempSuffix) &&
                               !AtomicFile.IsOwnedLeftover("a." + hex0 + BackupStore.PartialSuffix, AtomicFile.TempSuffix));

        // In a mod folder.
        var lMod = Path.Combine(scratch, "leftmods", "LMod");
        var ownedTemp = Touch(Path.Combine(lMod, "t", Owned("a_d.tex", AtomicFile.TempSuffix)));
        var freshTemp = Touch(Path.Combine(lMod, "t", Owned("b_d.tex", AtomicFile.TempSuffix)), old: false);
        var usersTemp = Touch(Path.Combine(lMod, "t", "a_d.tex" + AtomicFile.TempSuffix));
        var lOutside = Path.Combine(scratch, "leftoutside");
        var outsideTemp = Touch(Path.Combine(lOutside, Owned("x.tex", AtomicFile.TempSuffix)));
        var lLink = Path.Combine(lMod, "link");
        var lLinkKind = MakeDirLink(lLink, lOutside);
        var removedTemps = Applier.CleanTemps(lMod);
        Check("lo-temps-owned-removed", !File.Exists(ownedTemp) && removedTemps == 1, removedTemps.ToString());
        Check("lo-temps-fresh-kept", File.Exists(freshTemp));
        Check("lo-temps-users-kept", File.Exists(usersTemp));
        if (lLinkKind is null) Console.WriteLine("  SKIP lo-temps-link: no link could be made");
        else Check("lo-temps-link-not-followed", File.Exists(outsideTemp), lLinkKind);

        // In the backup store: only DataCompressor's own backups, files/ and the manifest's own temp.
        var lStore = new BackupStore(Path.Combine(scratch, "leftstore"));
        var lSrc = Path.Combine(scratch, "leftsrc");
        Directory.CreateDirectory(lSrc);
        File.WriteAllBytes(Path.Combine(lSrc, "c_d.tex"), [1, 2, 3]);
        lStore.EnsureBackup("lmod", "L Mod", lSrc, "c_d.tex");
        var ownedPartial = Touch(Path.Combine(lStore.Root, "lmod", "files", "a", Owned("y.tex", BackupStore.PartialSuffix)));
        var freshPartial = Touch(Path.Combine(lStore.Root, "lmod", "files", "a", Owned("z.tex", BackupStore.PartialSuffix)), old: false);
        var plainPartial = Touch(Path.Combine(lStore.Root, "lmod", "files", "a", "y.tex" + BackupStore.PartialSuffix));
        var manifestTemp = Touch(Path.Combine(lStore.Root, "lmod", Owned("manifest.json", AtomicFile.TempSuffix)));
        var noIndexPartial = Touch(Path.Combine(lStore.Root, "noindex", "files", Owned("q.tex", BackupStore.PartialSuffix)));
        var removedPartials = lStore.CleanPartials();
        Check("lo-partials-owned-removed", !File.Exists(ownedPartial) && !File.Exists(manifestTemp) && removedPartials == 2, removedPartials.ToString());
        Check("lo-partials-others-kept", File.Exists(freshPartial) && File.Exists(plainPartial) && File.Exists(noIndexPartial));
        Check("lo-partials-backup-intact", lStore.Load("lmod")?.Files.Count == 1 && File.Exists(lStore.BackupPath("lmod", "c_d.tex")));

        // Staging: whole job folders, nothing else.
        var lStaging = Path.Combine(scratch, "leftstaging");
        var oldJob = Path.Combine(lStaging, Guid.NewGuid().ToString("N"));
        Touch(Path.Combine(oldJob, "sub", "half.tex"));
        Touch(Path.Combine(oldJob, "x.tex"));
        Directory.SetLastWriteTimeUtc(Path.Combine(oldJob, "sub"), aged);
        Directory.SetLastWriteTimeUtc(oldJob, aged);
        var freshJob = Path.Combine(lStaging, Guid.NewGuid().ToString("N"));
        Touch(Path.Combine(freshJob, "x.tex"), old: false);
        var dottedDir = Path.Combine(lStaging, "ab." + Guid.NewGuid().ToString("N"));
        Touch(Path.Combine(dottedDir, "keep.txt"));
        Directory.SetLastWriteTimeUtc(dottedDir, aged);
        var otherDir = Path.Combine(lStaging, "notes");
        Touch(Path.Combine(otherDir, "keep.txt"));
        Directory.SetLastWriteTimeUtc(otherDir, aged);
        var stagingOutside = Path.Combine(scratch, "leftstagingoutside");
        var stagingOutsideFile = Touch(Path.Combine(stagingOutside, "precious.txt"));
        var linkJob = Path.Combine(lStaging, Guid.NewGuid().ToString("N"));
        var linkJobKind = MakeDirLink(linkJob, stagingOutside);
        var removedJobs = Applier.CleanStaging(lStaging);
        Check("lo-staging-old-job-removed", !Directory.Exists(oldJob), removedJobs.ToString());
        Check("lo-staging-fresh-and-other-kept", Directory.Exists(freshJob) && File.Exists(Path.Combine(otherDir, "keep.txt")) && Directory.Exists(dottedDir));
        if (linkJobKind is null) Console.WriteLine("  SKIP lo-staging-link: no link could be made");
        else Check("lo-staging-link-target-kept", File.Exists(stagingOutsideFile), linkJobKind);

        // A job leaves no folder behind even when the converter leaves a stray file in it.
        var sStaging = Path.Combine(scratch, "straystaging");
        var sStore = new BackupStore(Path.Combine(scratch, "straybackups"));
        var (sPlan, sFolder, _, _) = FreshMod("StrayMod");
        var strayConv = new FakeConverter { Mode = FakeConverter.Fault.Stray };
        var sResult = await Applier.ApplyAsync(sPlan, sFolder, sStore, strayConv, sStaging, null, CancellationToken.None);
        Check("lo-job-written", sResult.Written == 1, string.Join(" | ", sResult.Files.Select(f => f.Message)));
        Check("lo-job-folder-removed", !Directory.EnumerateFileSystemEntries(sStaging).Any(),
              string.Join(",", Directory.EnumerateFileSystemEntries(sStaging, "*", SearchOption.AllDirectories)));
        RemoveLink(lLink);
        RemoveLink(linkJob);
    }
}
finally
{
    try { Directory.Delete(scratch, true); } catch (IOException) { }
}

// ---- Settings import: KosHome's DataCompressor app saved pluginConfigs/KosHome/DataCompressor.json ------------------
{
    const string kosFile = """
        {
          "$type": "KosHome.Apps.DataCompressor.Configuration, KosHome",
          "Version": 1,
          "Diffuse": { "$type": "KosHome.Apps.DataCompressor.RolePolicy, KosHome", "Format": 1, "MaxSide": 2048 },
          "Normal": { "$type": "KosHome.Apps.DataCompressor.RolePolicy, KosHome", "Format": 0, "MaxSide": 0 },
          "Mask": { "$type": "KosHome.Apps.DataCompressor.RolePolicy, KosHome", "Format": 0, "MaxSide": 0 },
          "ProtectBody": true,
          "BackupFolder": "E:\\DCBackups",
          "BackupCapGb": 40,
          "Excluded": { "$type": "System.Collections.Generic.Dictionary`2[[System.String, System.Private.CoreLib],[System.Collections.Generic.List`1[[System.String, System.Private.CoreLib]], System.Private.CoreLib]], System.Private.CoreLib",
                        "Some Mod": [ "chara/x_d.tex" ] },
          "ImportedFrom": "AetherPress.json (2026-12-04)"
        }
        """;
    var k = SettingsJson.Deserialize<Configuration>(kosFile)!;
    Check("import-koshome-policies", k.Diffuse is { MaxSide: 2048 } && k.Normal is { MaxSide: 0 } && k.Mask is not null, $"{k.Diffuse?.MaxSide}");
    Check("import-koshome-folder-and-cap", k.BackupFolder == @"E:\DCBackups" && k.BackupCapGb == 40, $"{k.BackupFolder} {k.BackupCapGb}");
    Check("import-koshome-exclusions", k.Excluded is { } ex && ex["Some Mod"].SequenceEqual(["chara/x_d.tex"]));
    Check("import-koshome-keeps-aetherpress-note", k.ImportedFrom == "AetherPress.json (2026-12-04)"); // so AetherPress is not imported again
    var saved = SettingsJson.Serialize(k);
    Check("import-resave-has-no-koshome-name", !saved.Contains("KosHome") && saved.Contains("\"DataCompressor.RolePolicy, "), saved.Length.ToString());
    Check("import-resave-reads-back", SettingsJson.Deserialize<Configuration>(saved)!.Diffuse is { MaxSide: 2048 });
    Check("import-control-name-present", kosFile.Contains("\"KosHome.Apps.DataCompressor.RolePolicy, KosHome\""));
    foreach (var type in new[] { "KosHome.KosHomePlugin, KosHome", "KosHome.Apps.Quill14.Configuration, KosHome",
                                 "DataCompressor.RolePolicy, SomethingElse", "System.IO.FileInfo, System.Private.CoreLib" })
    {
        var json = kosFile.Replace("\"KosHome.Apps.DataCompressor.RolePolicy, KosHome\"", Newtonsoft.Json.JsonConvert.ToString(type));
        var refused = false;
        try { SettingsJson.Deserialize<Configuration>(json); }
        catch (Newtonsoft.Json.JsonSerializationException) { refused = true; }
        Check("import-refuses " + type, refused);
    }
    var root = Path.Combine("C:", "cfg");
    var own = Path.Combine(root, "DataCompressor", "DataCompressor.json");
    Check("import-candidates-own-then-koshome", SettingsJson.Candidates(own, root).SequenceEqual([own, Path.Combine(root, "KosHome", "DataCompressor.json")]));
    Check("backup-mark-unchanged", BackupStore.FormatId == "KosHome.DataCompressor.Backup"); // backups the KosHome app made carry it
}

Console.WriteLine(failures == 0 ? $"DataCompressor: {checks}/{checks} checks passed." : $"DataCompressor: {failures} of {checks} checks FAILED.");
return failures == 0 ? 0 : 1;

internal static class TestNative
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint size);

    public static string? ShortPath(string path)
    {
        var sb = new StringBuilder(1024);
        var n = GetShortPathNameW(path, sb, (uint)sb.Capacity);
        return n == 0 || n > sb.Capacity ? null : sb.ToString();
    }
}

/// <summary>Stands in for Penumbra's ConvertTextureFile: writes a regular BC7 .tex of the input's size with a full
/// chain (Penumbra's level count), or a deliberate fault.</summary>
internal sealed class FakeConverter : ITexConverter
{
    public enum Fault { None, Throw, WrongSize, Larger, Stray }

    public Fault Mode { get; set; }

    public int Calls { get; private set; }

    public Task ToBc7Async(string input, string output, CancellationToken cancel)
    {
        Calls++;
        cancel.ThrowIfCancellationRequested();
        if (Mode == Fault.Throw)
            throw new InvalidOperationException("Penumbra is not available");
        var info = TexFile.ReadInfo(input, out var error) ?? throw new InvalidDataException(error);
        var w = Mode == Fault.WrongSize ? info.Width / 2 : info.Width;
        var h = Mode == Fault.WrongSize ? info.Height / 2 : info.Height;
        var mips = TexFile.FullChainLevels(w, h);
        var header = TexFile.BuildHeader(TexFile.Texture2D, TexFile.Bc7, w, h, mips, false, 0, [0, 1, 2]);
        using var s = new FileStream(output, FileMode.CreateNew);
        s.Write(header);
        s.Write(new byte[TexFile.ChainBytes(TexFile.Bc7, w, h, 0, mips)]);
        if (Mode == Fault.Larger)
            s.Write(new byte[new FileInfo(input).Length]);
        if (Mode == Fault.Stray) // a side file left next to the output, as a crashed or cancelled conversion could
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(output)!, "stray.tmp"), [9]);
        return Task.CompletedTask;
    }
}
