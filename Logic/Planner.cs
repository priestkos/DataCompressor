namespace DataCompressor.Logic;

/// <summary>How a planned change is produced.</summary>
internal enum PlanSteps
{
    None,

    /// <summary>Drop the top stored mip levels: bytes copied, nothing re-encoded.</summary>
    DropOnly,

    /// <summary>Penumbra converts BGRA to BC7 with a fresh mip chain.</summary>
    ConvertOnly,

    /// <summary>Drop stored levels first (smaller input), then convert.</summary>
    DropThenConvert,

    /// <summary>No smaller levels stored: convert first (Penumbra makes the chain), then drop its top levels.</summary>
    ConvertThenDrop,
}

/// <summary>The decision for one texture. <see cref="Change"/> false means it is left exactly as it is, for
/// <see cref="Reason"/>.</summary>
internal sealed record TexPlan(TexEntry Entry, bool Change, string Reason, uint NewFormat, int NewWidth, int NewHeight, int Drop,
                               PlanSteps Steps, long NewSize)
{
    public long Saving => Change ? Entry.Size - NewSize : 0;

    /// <summary>Video memory change estimate (pixel data only).</summary>
    public long VramSaving => Change && Entry.Info is { } i ? i.DataBytes - (NewSize - TexFile.HeaderSize) : 0;
}

/// <summary>A mod's plan with its totals, for the preview list.</summary>
internal sealed record ModPlan(ModScan Scan, IReadOnlyList<TexPlan> Textures)
{
    public IEnumerable<TexPlan> Changes => Textures.Where(t => t.Change);

    public int ChangeCount => Textures.Count(t => t.Change);

    public long Saving => Changes.Sum(t => t.Saving);

    public long VramSaving => Changes.Sum(t => t.VramSaving);

    public long BytesBefore => Changes.Sum(t => t.Entry.Size);

    public long TextureBytes => Textures.Sum(t => t.Entry.Size);
}

/// <summary>Decides, per texture, whether and how to shrink it. Rules, in order:
/// excluded, not a diffuse/normal, a mask (never touched, whatever the policy), body protection, unreadable or irregular header → left alone.
/// Shrinking only drops whole mip levels (exact halving), so the texture keeps the pixels its author stored.
/// Format: plain BGRA becomes BC7 when the role's rule says so; anything already block-compressed keeps its format,
/// because re-encoding it loses quality and with BC7 as the only target never saves a byte.
/// A block-compressed result needs both sides a multiple of 4 (D3D's rule for the top level of a BC texture).</summary>
internal static class Planner
{
    public static TexPlan Plan(TexEntry e, RolePolicy policy, bool protectBody, bool excluded)
    {
        TexPlan Keep(string why) => new(e, false, why, e.Info?.Format ?? 0, e.Info?.Width ?? 0, e.Info?.Height ?? 0, 0, PlanSteps.None, e.Size);

        if (excluded)
            return Keep("excluded by you");
        switch (e.Role)
        {
            case TexRole.Unused: return Keep("not used by the mod");
            case TexRole.Id: return Keep("ID map: never compressed");
            case TexRole.NotCharacter: return Keep("not a character texture (UI, VFX or world)");
            case TexRole.Other: return Keep("role not clear from its name");
            case TexRole.Mixed: return Keep("used for more than one role");
            case TexRole.Mask: return Keep("mask: always kept uncompressed");
        }

        if (protectBody && e.Body)
            return Keep("body, skin, face or hair (protected)");
        if (e.Info is not { } info)
            return Keep($"unreadable: {e.HeaderError ?? "no header"}");
        if (!info.IsRegular)
            return Keep("irregular mip table: left as the author shipped it");

        var convert = policy.Format == TargetFormat.Bc7 && TexFile.IsBgra8(info.Format);
        var targetFormat = convert ? TexFile.Bc7 : info.Format;
        var block = TexFile.IsBlockCompressed(targetFormat);
        var notes = new List<string>();

        if (convert && (info.Width % 4 != 0 || info.Height % 4 != 0))
        {
            convert = false;
            targetFormat = info.Format;
            block = TexFile.IsBlockCompressed(targetFormat);
            notes.Add("size is not a multiple of 4, so it stays BGRA");
        }

        // Halvings needed to fit the size rule; each must be exact, and a BC result must stay a multiple of 4.
        var drop = 0;
        if (policy.MaxSide > 0 && Math.Max(info.Width, info.Height) > policy.MaxSide)
        {
            var want = 0;
            while (Math.Max(info.Width >> want, info.Height >> want) > policy.MaxSide)
                want++;
            var ok = (info.Width & ((1 << want) - 1)) == 0 && (info.Height & ((1 << want) - 1)) == 0 &&
                     (!block || ((info.Width >> want) % 4 == 0 && (info.Height >> want) % 4 == 0));
            if (!ok)
                notes.Add("cannot be halved evenly, size kept");
            else
                drop = want;
        }

        var steps = PlanSteps.None;
        if (drop > 0)
        {
            if (info.UsableMips > drop)
            {
                steps = convert ? PlanSteps.DropThenConvert : PlanSteps.DropOnly;
            }
            else if (convert && TexFile.FullChainLevels(info.Width, info.Height) > drop)
            {
                steps = PlanSteps.ConvertThenDrop;
            }
            else
            {
                notes.Add("no smaller copy is stored, size kept");
                drop = 0;
            }
        }

        if (drop == 0 && convert)
            steps = PlanSteps.ConvertOnly;
        if (steps == PlanSteps.None)
            return Keep(notes.Count > 0 ? string.Join("; ", notes) : Within(info, policy));

        var w = Math.Max(1, info.Width >> drop);
        var h = Math.Max(1, info.Height >> drop);
        var mipsAfter = steps switch
        {
            PlanSteps.DropOnly => info.UsableMips - drop,
            PlanSteps.ConvertThenDrop => TexFile.FullChainLevels(info.Width, info.Height) - drop,
            _ => TexFile.FullChainLevels(w, h), // Penumbra rebuilds the chain from the new top level
        };
        var newSize = TexFile.HeaderSize + TexFile.ChainBytes(targetFormat, w, h, 0, mipsAfter);
        if (newSize >= e.Size)
            return Keep("would not get smaller");

        var what = new List<string>();
        if (convert)
            what.Add($"{TexFile.FormatName(info.Format)} to BC7");
        if (drop > 0)
            what.Add($"{info.Width}x{info.Height} to {w}x{h}");
        what.AddRange(notes);
        return new TexPlan(e, true, string.Join("; ", what), targetFormat, w, h, drop, steps, newSize);
    }

    private static string Within(TexInfo info, RolePolicy policy) =>
        TexFile.IsBlockCompressed(info.Format) ? "already compressed" :
        policy.Format == TargetFormat.Keep ? "within your rule (format kept)" : $"{TexFile.FormatName(info.Format)} is not converted";

    public static ModPlan PlanMod(ModScan scan, Configuration config)
    {
        var modExcluded = config.IsModExcluded(scan.ModDir);
        var list = scan.Textures
                       .Select(t => Plan(t, config.PolicyFor(t.Role), config.ProtectBody, modExcluded || config.IsExcluded(scan.ModDir, t.Rel)))
                       .ToList();
        return new ModPlan(scan, list);
    }
}
