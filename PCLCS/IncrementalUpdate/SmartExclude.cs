#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PCLCS.IncrementalUpdate;

/// <summary>
/// Pulses Easier 的「智能剔除」归属表（优化/渲染类模组的 config 文件在更新时保持玩家本地版本）。
/// 表数据来自 Easier v0.13.19 的 config_exclude.py，已规范化；以后新增模组只需补键。
/// </summary>
public static class SmartExclude {
    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal) {
        "sodium",
        "iris",
        "irisshaders",
        "oculus",
        "optifine",
        "embeddium",
        "rubidium",
        "magnesium",
        "xenon",
        "xenonforge",
        "vulkanmod",
        "chloride",
        "flerovium",
        "canvas",
        "canvasrenderer",
        "nothirium",
        "nvidium",
        "sodiumextra",
        "sodiumextras",
        "sodiumoptionsapi",
        "sodiumdynamiclights",
        "sodiumleafculling",
        "embeddiumplus",
        "rubidiumextra",
        "embeddiumextra",
        "distanthorizons",
        "voxy",
        "betterclouds",
        "bettergrassify",
        "bettergrass",
        "fism",
        "fastershadowmapper",
        "immediatelyfast",
        "entityculling",
        "moreculling",
        "dynamicfps",
        "badoptimizations",
        "ferritecore",
        "krypton",
        "kryptonfnp",
        "lithium",
        "modernfix",
        "modernfixmvus",
        "memoryleakfix",
        "debugify",
        "c2me",
        "c2mefabric",
        "c2meneoforge",
        "modelfix",
        "modelgapfix",
        "ebe",
        "enhancedblockentities",
        "obe",
        "optimizedblockentities",
        "betterblockentities",
        "bbeconfig",
        "bbe",
        "particlecore",
        "scalablelux",
        "starlight",
        "starlightforge",
        "lazydfu",
        "fastload",
        "threadtweak",
        "cullleaves",
        "culllessleaves",
        "culllessleavesreforged",
        "fastpaintings",
        "betterbeds",
        "asyncparticles",
        "fpsreducer",
        "exordium",
        "redirected",
        "saturn",
        "pluto",
        "radium",
        "canary",
        "gputape",
        "gpubooster",
        "smoothboot",
        "smoothbootfabric",
        "smoothbootreloaded",
        "dashloader",
        "fastanim",
        "fasterentityanimations",
        "renderscale",
        "entityviewdistance",
        "fastchest",
        "foamfix",
        "phosphor",
        "clumps",
        "lyclumps",
        "stutterfix",
        "videotape",
        "betterbiomeblend",
        "bbrb",
        "betterbiomereblend",
        "ixeris",
        "gnetum",
        "asynclogger",
        "kerria",
        "kerriaopt",
        "jasione",
        "dypsis",
        "efficienthashing",
        "randomoptimization",
        "mixinbooster",
        "fastevent",
        "lightspeedre",
        "lightspeed",
        "0pack2reload",
        "opack2reload",
        "threatengl",
        "performant",
        "betterfps",
        "vanillafix"
    };

    private static readonly HashSet<string> GenericSuffixes = new(StringComparer.Ordinal) {
        "options", "option", "config", "configs", "settings", "setting", "client", "common", "server",
        "mixins", "mixin", "tweak", "tweaks", "optimization", "optimizations", "extra", "extras",
        "v1", "v2", "v3", "v4", "version"
    };

    public static string Normalize(string text) {
        if (string.IsNullOrEmpty(text)) return "";
        System.Text.StringBuilder builder = new();
        foreach (char c in text) {
            char lower = char.ToLowerInvariant(c);
            if (lower < 128 && char.IsLetterOrDigit(lower)) builder.Append(lower);
        }
        return builder.ToString();
    }

    public static bool IsProtected(string relativePath) {
        string path = (relativePath ?? "").Replace('\\', '/').Trim('/');
        if (path.Length == 0) return false;
        string[] parts = path.Split('/');
        if (parts.Length < 2 || !parts[0].Equals("config", StringComparison.OrdinalIgnoreCase)) return false;
        List<string> candidates = new();
        if (parts.Length >= 3) candidates.Add(Normalize(parts[1]));
        string file = parts[parts.Length - 1];
        int dot = file.LastIndexOf('.');
        string stem = dot > 0 ? file.Substring(0, dot) : file;
        List<string> tokens = Split(stem);
        if (tokens.Count > 0) {
            candidates.Add(string.Concat(tokens));
            while (tokens.Count > 1 && GenericSuffixes.Contains(tokens[tokens.Count - 1])) {
                tokens.RemoveAt(tokens.Count - 1);
                candidates.Add(string.Concat(tokens));
            }
        }
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string candidate in candidates) {
            if (candidate.Length == 0 || !seen.Add(candidate)) continue;
            if (Keys.Contains(candidate)) return true;
        }
        return false;
    }

    private static List<string> Split(string text) {
        List<string> result = new();
        System.Text.StringBuilder buffer = new();
        foreach (char c in (text ?? "").ToLowerInvariant()) {
            if (c < 128 && char.IsLetterOrDigit(c)) buffer.Append(c);
            else if (buffer.Length > 0) {
                result.Add(buffer.ToString());
                buffer.Clear();
            }
        }
        if (buffer.Length > 0) result.Add(buffer.ToString());
        return result;
    }
}
