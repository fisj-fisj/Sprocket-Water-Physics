using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SprocketWaterPhysics
{
    /// <summary>
    /// Water roles stored as a short tag inside the design's own description, for example
    ///   [water f=3,5,8-12 p=7:50:ra,9:20 pad=3]
    ///
    /// Sprocket parts have no editable name (a part only carries the GUID of its type), but a design's description
    /// is saved in the blueprint, so the tag survives renaming, copying and sharing the design.
    ///
    ///   f=    VUIDs of floatable parts (ranges allowed: 8-12)
    ///   p=    propellers, each  vuid:thrustKN[:flags]   (r = reverse thrust, a = along the part's own axis)
    ///   pad=  paddle tracks on, with the strength in kN per m/s
    ///
    /// Only the tag is touched; any text the player wrote in the description stays as it is.
    /// </summary>
    internal static class DesignTag
    {
        static readonly Regex TagRx = new(@"\[water\b([^\]]*)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RangeRx = new(@"^(\d+)(?:-(\d+))?$", RegexOptions.Compiled);
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>The tag text for a design, or "" when it has no water roles at all.</summary>
        public static string Encode(DesignData d)
        {
            if (d == null) return "";
            var floats = new List<int>();
            var props = new List<PartEntry>();
            foreach (var p in d.ByVuid.Values)
            {
                if (p.Floatable) floats.Add(p.Vuid);
                if (p.Propeller) props.Add(p);
            }
            if (floats.Count == 0 && props.Count == 0 && !d.PaddleTracks) return "";

            floats.Sort();
            props.Sort((a, b) => a.Vuid.CompareTo(b.Vuid));

            var sb = new StringBuilder("[water");
            if (floats.Count > 0) sb.Append(" f=").Append(Ranges(floats));
            if (props.Count > 0)
                sb.Append(" p=").Append(string.Join(",", props.Select(p =>
                    p.Vuid.ToString(Inv) + ":" + p.PropThrustKN.ToString("0.##", Inv) +
                    ((p.PropReverse ? "r" : "") + (p.PropAlongPart ? "a" : "") is { Length: > 0 } fl ? ":" + fl : ""))));
            if (d.PaddleTracks) sb.Append(" pad=").Append(d.PaddleStrengthKN.ToString("0.##", Inv));
            return sb.Append(']').ToString();
        }

        /// <summary>Roles read from a description's tag, or null when it has no tag. Geometry is left empty (measured later).</summary>
        public static DesignData Decode(string description)
        {
            var m = TagRx.Match(description ?? "");
            if (!m.Success) return null;

            var d = new DesignData();
            var byId = new Dictionary<int, PartEntry>();
            PartEntry Get(int id)
            {
                if (!byId.TryGetValue(id, out var e)) byId[id] = e = new PartEntry { Vuid = id, Floatable = false };
                return e;
            }

            foreach (var tok in m.Groups[1].Value.Split(new[] { ' ', '\t', '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = tok.IndexOf('=');
                if (eq <= 0) continue;
                string key = tok.Substring(0, eq).ToLowerInvariant();
                string val = tok.Substring(eq + 1);
                switch (key)
                {
                    case "f":
                        foreach (var id in ParseIds(val)) Get(id).Floatable = true;
                        break;
                    case "p":
                        foreach (var item in val.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            var bits = item.Split(':');
                            if (!int.TryParse(bits[0], NumberStyles.Integer, Inv, out int id)) continue;
                            var e = Get(id);
                            e.Propeller = true;
                            if (bits.Length > 1 && float.TryParse(bits[1], NumberStyles.Float, Inv, out float kn))
                                e.PropThrustKN = Math.Clamp(kn, 0f, 1000f);
                            if (bits.Length > 2)
                            {
                                e.PropReverse = bits[2].IndexOf('r') >= 0;
                                e.PropAlongPart = bits[2].IndexOf('a') >= 0;
                            }
                        }
                        break;
                    case "pad":
                        if (float.TryParse(val, NumberStyles.Float, Inv, out float pad))
                        {
                            d.PaddleTracks = true;
                            d.PaddleStrengthKN = Math.Clamp(pad, 0.1f, 100f);
                        }
                        break;
                }
            }
            d.Parts = byId.Values.ToList();
            d.Reindex();
            return d;
        }

        /// <summary>The first tag found in a description ("" if none).</summary>
        public static string Extract(string description)
        {
            var m = TagRx.Match(description ?? "");
            return m.Success ? m.Value : "";
        }

        /// <summary>The description with its tag replaced by <paramref name="tag"/> (removed when the tag is empty).</summary>
        public static string Merge(string description, string tag)
        {
            string rest = TagRx.Replace(description ?? "", "").TrimEnd();
            if (string.IsNullOrEmpty(tag)) return rest;
            return rest.Length == 0 ? tag : rest + "\n" + tag;
        }

        static string Ranges(List<int> sorted)
        {
            var parts = new List<string>();
            int i = 0;
            while (i < sorted.Count)
            {
                int j = i;
                while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1) j++;
                if (j - i >= 2) parts.Add($"{sorted[i].ToString(Inv)}-{sorted[j].ToString(Inv)}");
                else for (int k = i; k <= j; k++) parts.Add(sorted[k].ToString(Inv));
                i = j + 1;
            }
            return string.Join(",", parts);
        }

        static IEnumerable<int> ParseIds(string list)
        {
            foreach (var item in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var m = RangeRx.Match(item);
                if (!m.Success) continue;
                int a = int.Parse(m.Groups[1].Value, Inv);
                int b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, Inv) : a;
                if (b < a || b - a > 10000) continue;
                for (int id = a; id <= b; id++) yield return id;
            }
        }
    }
}
