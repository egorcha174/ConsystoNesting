namespace Consysto.Nesting.Core;

public enum LaserAssistGas
{
    Auto = 0,
    O2 = 1,
    Air = 2,
    N2 = 3
}

public sealed record LaserCuttingRegime(
    string CanonicalMaterial,
    double ThicknessMm,
    double PowerKw,
    LaserAssistGas AssistGas,
    double CutSpeedMmPerMin,
    double PierceSeconds,
    int SampleCount,
    bool IsInterpolated,
    string SourceNote);

public static partial class LaserCuttingModes
{
    public static readonly double[] StandardPowersKw =
    [
        1.0, 1.5, 2.0, 3.0, 4.0, 6.0, 8.0, 10.0, 12.0, 15.0, 20.0, 30.0
    ];

    public static string NormalizeMaterial(string? material)
    {
        string m = (material ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(m)) return "Сталь";

        if (m.Contains("оцинк") || m.Contains("galv") || m.Contains("dx51") || m.Contains("zn"))
            return "Оцинкованная сталь";
        if (m.Contains("нерж") || m.Contains("aisi") || m.Contains("12х18") || m.Contains("08х18") ||
            m.Contains("stainless") || m.Contains("inox") || m.Contains("304") || m.Contains("316") || m.Contains("430"))
            return "Нержавеющая сталь";
        if (m.Contains("алюм") || m.Contains("амг") || m.Contains("амц") || m.Contains("д16") ||
            m.Contains("ад31") || m.Contains("alum") || m.Contains("5052") || m.Contains("6061"))
            return "Алюминий";
        if (m.Contains("латун") || m.Contains("л63") || m.Contains("brass") ||
            m.Contains("мед") || m.Contains("м1") || m.Contains("copper"))
            return "Медь / латунь";
        if (m.Contains("титан") || m.Contains("вт1") || m.Contains("titan"))
            return "Титан";
        if (m.Contains("сталь") || m.Contains("ст3") || m.Contains("09г2с") || m.Contains("х/к") ||
            m.Contains("г/к") || m.Contains("черн") || m.Contains("углерод") || m.Contains("hardox") ||
            m.Contains("s235") || m.Contains("s355") || m.Contains("steel") || m == "cs")
            return "Сталь";

        return "Сталь";
    }

    public static bool IsKnownMaterial(string? material)
    {
        if (string.IsNullOrWhiteSpace(material)) return false;
        string m = material.Trim().ToLowerInvariant();
        return m.Contains("оцинк") || m.Contains("galv") || m.Contains("dx51") || m.Contains("zn") ||
               m.Contains("нерж") || m.Contains("aisi") || m.Contains("12х18") || m.Contains("08х18") ||
               m.Contains("stainless") || m.Contains("inox") || m.Contains("304") || m.Contains("316") || m.Contains("430") ||
               m.Contains("алюм") || m.Contains("амг") || m.Contains("амц") || m.Contains("д16") ||
               m.Contains("ад31") || m.Contains("alum") || m.Contains("5052") || m.Contains("6061") ||
               m.Contains("латун") || m.Contains("л63") || m.Contains("brass") ||
               m.Contains("мед") || m.Contains("м1") || m.Contains("copper") ||
               m.Contains("титан") || m.Contains("вт1") || m.Contains("titan") ||
               m.Contains("сталь") || m.Contains("ст3") || m.Contains("09г2с") || m.Contains("х/к") ||
               m.Contains("г/к") || m.Contains("черн") || m.Contains("углерод") || m.Contains("hardox") ||
               m.Contains("s235") || m.Contains("s355") || m.Contains("steel") || m == "cs";
    }

    public static string FormatGas(LaserAssistGas gas) => gas switch
    {
        LaserAssistGas.O2 => "O₂",
        LaserAssistGas.Air => CoreLoc.T("Воздух", "Air"),
        LaserAssistGas.N2 => "N₂",
        _ => CoreLoc.T("Авто", "Auto")
    };

    public static LaserAssistGas ParseGas(string? raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s is "o2" or "o₂" or "кислород" or "oxygen") return LaserAssistGas.O2;
        if (s is "air" or "воздух") return LaserAssistGas.Air;
        if (s is "n2" or "n₂" or "азот" or "nitrogen") return LaserAssistGas.N2;
        return LaserAssistGas.Auto;
    }

    public static LaserCuttingRegime Resolve(
        string? material,
        double thicknessMm,
        double laserPowerKw = 3.0,
        LaserAssistGas requestedGas = LaserAssistGas.Auto)
    {
        double power = double.IsFinite(laserPowerKw) && laserPowerKw > 0
            ? Math.Clamp(laserPowerKw, 0.5, 30.0)
            : 3.0;
        double thk = double.IsFinite(thicknessMm) && thicknessMm > 0
            ? Math.Clamp(thicknessMm, 0.2, 80.0)
            : 2.0;

        string canonical = NormalizeMaterial(material);
        bool knownMat = IsKnownMaterial(material);

        var matChain = canonical switch
        {
            "Оцинкованная сталь" => new[] { "Оцинкованная сталь", "Сталь" },
            "Титан" => new[] { "Титан", "Нержавеющая сталь", "Сталь" },
            _ => new[] { canonical, "Сталь" }
        };

        var gasOrder = BuildGasPriority(canonical, thk, power, requestedGas);
        double snappedPower = SnapNearestPower(power);

        double speedMPerMin = 3.0;
        LaserAssistGas resolvedGas = gasOrder[0];
        int samples = 0;
        bool interpolated = false;
        string matchedMat = canonical;
        bool found = false;

        foreach (string candidateMat in matChain)
        {
            foreach (var g in gasOrder)
            {
                if (TryResolveSpeed(candidateMat, snappedPower, g, thk, out double s, out int cnt, out bool interp))
                {
                    speedMPerMin = s;
                    resolvedGas = g == LaserAssistGas.Auto ? gasOrder[0] : g;
                    samples = cnt;
                    interpolated = interp || Math.Abs(power - snappedPower) > 0.05 || candidateMat != canonical;
                    matchedMat = candidateMat;
                    found = true;
                    break;
                }
            }
            if (found) break;

            // Try any power for the same material + preferred gases
            foreach (var g in gasOrder)
            {
                if (TryResolveSpeedAcrossPowers(candidateMat, power, g, thk, out double s, out int cnt))
                {
                    speedMPerMin = s;
                    resolvedGas = g == LaserAssistGas.Auto ? gasOrder[0] : g;
                    samples = cnt;
                    interpolated = true;
                    matchedMat = candidateMat;
                    found = true;
                    break;
                }
            }
            if (found) break;
        }

        // If custom intermediate power differs from snappedPower, scale linearly from bounding standard powers if available
        if (found && Math.Abs(power - snappedPower) > 0.05 &&
            TryResolveSpeedAcrossPowers(matchedMat, power, resolvedGas, thk, out double interpPowSpeed, out int interpCnt))
        {
            speedMPerMin = interpPowSpeed;
            samples = Math.Max(samples, interpCnt);
            interpolated = true;
        }

        double speedMmPerMin = Math.Round(Math.Clamp(speedMPerMin, 0.15, 70.0) * 1000.0, 0);
        double pierceSec = ResolvePierceSeconds(matchedMat, power, thk);

        string note = !knownMat && !string.IsNullOrWhiteSpace(material)
            ? CoreLoc.T($"Материал «{material}» оценён по базе «{matchedMat}».", $"Material \"{material}\" estimated from \"{matchedMat}\" modes.")
            : matchedMat != canonical
                ? CoreLoc.T($"Для «{canonical}» использованы режимы «{matchedMat}».", $"Modes for \"{matchedMat}\" used for \"{canonical}\".")
                : "";

        return new LaserCuttingRegime(
            canonical,
            thk,
            power,
            resolvedGas,
            speedMmPerMin,
            pierceSec,
            samples,
            interpolated,
            note);
    }

    private static LaserAssistGas[] BuildGasPriority(string canonicalMat, double thicknessMm, double powerKw, LaserAssistGas requested)
    {
        if (requested != LaserAssistGas.Auto)
        {
            return requested switch
            {
                LaserAssistGas.O2 => [LaserAssistGas.O2, LaserAssistGas.Air, LaserAssistGas.N2, LaserAssistGas.Auto],
                LaserAssistGas.Air => [LaserAssistGas.Air, LaserAssistGas.N2, LaserAssistGas.O2, LaserAssistGas.Auto],
                LaserAssistGas.N2 => [LaserAssistGas.N2, LaserAssistGas.Air, LaserAssistGas.O2, LaserAssistGas.Auto],
                _ => [LaserAssistGas.Air, LaserAssistGas.N2, LaserAssistGas.O2, LaserAssistGas.Auto]
            };
        }

        if (canonicalMat is "Сталь" or "Оцинкованная сталь")
        {
            double airThresholdMm = powerKw <= 3.5 ? 2.0 : (powerKw <= 6.5 ? 4.0 : 6.0);
            return thicknessMm <= airThresholdMm
                ? [LaserAssistGas.Air, LaserAssistGas.N2, LaserAssistGas.O2, LaserAssistGas.Auto]
                : [LaserAssistGas.O2, LaserAssistGas.Air, LaserAssistGas.N2, LaserAssistGas.Auto];
        }

        if (canonicalMat == "Медь / латунь")
            return [LaserAssistGas.N2, LaserAssistGas.O2, LaserAssistGas.Air, LaserAssistGas.Auto];

        // Нержавеющая сталь, Алюминий, Титан
        return [LaserAssistGas.N2, LaserAssistGas.Air, LaserAssistGas.O2, LaserAssistGas.Auto];
    }

    private static double SnapNearestPower(double powerKw)
    {
        double best = 3.0;
        double bestDist = double.MaxValue;
        foreach (double p in StandardPowersKw)
        {
            double d = Math.Abs(p - powerKw);
            if (d < bestDist)
            {
                bestDist = d;
                best = p;
            }
        }
        return best;
    }

    private static bool TryResolveSpeed(
        string material,
        double powerKw,
        LaserAssistGas gas,
        double thicknessMm,
        out double speedMPerMin,
        out int samples,
        out bool interpolated)
    {
        speedMPerMin = 0;
        samples = 0;
        interpolated = false;

        var list = new List<CutModeEntry>();
        foreach (var e in CutEntries)
        {
            if (e.Material == material && Math.Abs(e.PowerKw - powerKw) < 0.05 && e.Gas == gas)
                list.Add(e);
        }
        if (list.Count == 0) return false;
        list.Sort((a, b) => a.ThicknessMm.CompareTo(b.ThicknessMm));

        foreach (var e in list)
        {
            if (Math.Abs(e.ThicknessMm - thicknessMm) <= 0.05)
            {
                speedMPerMin = e.SpeedMPerMin;
                samples = e.Samples;
                interpolated = false;
                return true;
            }
        }

        interpolated = true;
        if (thicknessMm < list[0].ThicknessMm)
        {
            var first = list[0];
            double ratio = first.ThicknessMm / Math.Max(0.2, thicknessMm);
            speedMPerMin = Math.Clamp(first.SpeedMPerMin * Math.Pow(ratio, 1.15), 0.15, 65.0);
            samples = first.Samples;
            return true;
        }

        if (thicknessMm > list[^1].ThicknessMm)
        {
            var last = list[^1];
            double ratio = last.ThicknessMm / thicknessMm;
            speedMPerMin = Math.Clamp(last.SpeedMPerMin * Math.Pow(ratio, 1.25), 0.15, 65.0);
            samples = last.Samples;
            return true;
        }

        for (int i = 0; i < list.Count - 1; i++)
        {
            var a = list[i];
            var b = list[i + 1];
            if (thicknessMm >= a.ThicknessMm && thicknessMm <= b.ThicknessMm)
            {
                double t = (thicknessMm - a.ThicknessMm) / Math.Max(1e-6, b.ThicknessMm - a.ThicknessMm);
                // Interpolate inverse speed (time per meter) linearly
                double invA = 1.0 / Math.Max(0.05, a.SpeedMPerMin);
                double invB = 1.0 / Math.Max(0.05, b.SpeedMPerMin);
                double inv = invA + (invB - invA) * t;
                speedMPerMin = 1.0 / Math.Max(1e-4, inv);
                samples = a.Samples + b.Samples;
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveSpeedAcrossPowers(
        string material,
        double targetPowerKw,
        LaserAssistGas gas,
        double thicknessMm,
        out double speedMPerMin,
        out int samples)
    {
        speedMPerMin = 0;
        samples = 0;

        var powers = CutEntries
            .Where(e => e.Material == material && e.Gas == gas)
            .Select(e => e.PowerKw)
            .Distinct()
            .OrderBy(p => p)
            .ToList();
        if (powers.Count == 0) return false;

        double pLow = powers.Where(p => p <= targetPowerKw).DefaultIfEmpty(powers[0]).Max();
        double pHigh = powers.Where(p => p >= targetPowerKw).DefaultIfEmpty(powers[^1]).Min();

        if (!TryResolveSpeed(material, pLow, gas, thicknessMm, out double vLow, out int sLow, out _))
            return false;
        if (Math.Abs(pHigh - pLow) < 0.05 ||
            !TryResolveSpeed(material, pHigh, gas, thicknessMm, out double vHigh, out int sHigh, out _))
        {
            double scale = Math.Pow(targetPowerKw / Math.Max(0.5, pLow), 0.75);
            speedMPerMin = Math.Clamp(vLow * scale, 0.15, 65.0);
            samples = sLow;
            return true;
        }

        double k = (targetPowerKw - pLow) / (pHigh - pLow);
        double invLow = 1.0 / Math.Max(0.05, vLow);
        double invHigh = 1.0 / Math.Max(0.05, vHigh);
        speedMPerMin = Math.Clamp(1.0 / (invLow + (invHigh - invLow) * k), 0.15, 65.0);
        samples = sLow + sHigh;
        return true;
    }

    private static double ResolvePierceSeconds(string material, double powerKw, double thicknessMm)
    {
        int band = powerKw <= 2.0 ? 0 : (powerKw <= 4.5 ? 1 : (powerKw <= 8.5 ? 2 : 3));
        var list = PierceEntries
            .Where(e => e.Material == material && e.PowerBand == band)
            .OrderBy(e => e.ThicknessMm)
            .ToList();

        if (list.Count == 0)
        {
            list = PierceEntries
                .Where(e => e.Material == material)
                .GroupBy(e => e.ThicknessMm)
                .Select(g => new PierceModeEntry(material, band, g.Key, g.Average(x => x.PierceSeconds), g.Sum(x => x.Samples)))
                .OrderBy(e => e.ThicknessMm)
                .ToList();
        }

        if (list.Count > 0)
        {
            foreach (var e in list)
            {
                if (Math.Abs(e.ThicknessMm - thicknessMm) <= 0.1)
                    return Math.Round(e.PierceSeconds, 2);
            }

            if (thicknessMm >= list[0].ThicknessMm && thicknessMm <= list[^1].ThicknessMm)
            {
                for (int i = 0; i < list.Count - 1; i++)
                {
                    var a = list[i];
                    var b = list[i + 1];
                    if (thicknessMm >= a.ThicknessMm && thicknessMm <= b.ThicknessMm)
                    {
                        double t = (thicknessMm - a.ThicknessMm) / Math.Max(1e-6, b.ThicknessMm - a.ThicknessMm);
                        return Math.Round(a.PierceSeconds + (b.PierceSeconds - a.PierceSeconds) * t, 2);
                    }
                }
            }
        }

        // Smooth monotonic fallback calibrated to fiber laser piercing (seconds)
        double baseSec = thicknessMm <= 1.5 ? 0.15
            : thicknessMm <= 3.0 ? 0.30
            : thicknessMm <= 6.0 ? 0.70
            : thicknessMm <= 10.0 ? 1.25
            : thicknessMm <= 16.0 ? 2.20
            : 3.10;
        double powerFactor = Math.Clamp(Math.Sqrt(3.0 / Math.Max(0.5, powerKw)), 0.45, 1.8);
        return Math.Round(Math.Clamp(baseSec * powerFactor, 0.05, 12.0), 2);
    }
}
