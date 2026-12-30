using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MeetingAudio
{
    // Voice numbers are local to a single decoder pass. A manual name is
    // attached to the times at which that voice spoke in this particular WAV.
    internal sealed class SpeakerNames
    {
        const string Header = "Звукозапись · Имена собеседников · 1";
        readonly List<Cue> manual = new List<Cue>();
        public int Unmatched { get; private set; }

        static bool Named(Cue row)
        {
            return row.SpeakerId > 0 && !String.IsNullOrEmpty(row.Speaker)
                && row.Speaker != "Собеседник " + row.SpeakerId;
        }

        public static SpeakerNames Load(string path, IEnumerable<Cue> previous)
        {
            var result = new SpeakerNames();
            if (!File.Exists(path))
            {
                // Older versions saved only labels in SRT. Keep existing
                // human-readable names, never the transient speaker numbers.
                result.manual.AddRange(previous.Where(Named).Select(row => row.Copy()));
                return result;
            }
            const string error = "Не удалось прочитать файл имён собеседников. Проверьте файл ";
            var lines = File.ReadAllLines(path);
            if (lines.Length == 0 || lines[0] != Header)
                throw new InvalidDataException(error + Path.GetFileName(path));
            for (int i = 1; i < lines.Length; ++i)
            {
                var fields = lines[i].Split('\t');
                long begin, end;
                if (fields.Length != 4 || (fields[0] != "manual" && fields[0] != "auto") ||
                    !Int64.TryParse(fields[1], out begin) || !Int64.TryParse(fields[2], out end) ||
                    begin < 0 || end < begin || String.IsNullOrWhiteSpace(fields[3]) ||
                    fields[3].Length > 80 || fields[3].Any(Char.IsControl))
                    throw new InvalidDataException(error + Path.GetFileName(path));
                if (fields[0] == "manual")
                    result.manual.Add(new Cue { StartMs = begin, EndMs = end, Speaker = fields[3] });
            }
            return result;
        }

        public void Rename(IList<Cue> rows, int id, string name)
        {
            string oldName = rows.First(c => c.SpeakerId == id).Speaker;
            manual.RemoveAll(c => c.Speaker == oldName || c.Speaker == name);
            foreach (var row in rows.Where(c => c.SpeakerId == id))
                manual.Add(new Cue { StartMs = row.StartMs, EndMs = row.EndMs, Speaker = name });
        }

        public bool Match(List<Cue> rows)
        {
            if (manual.Count == 0) return false;
            var ranges = manual.OrderBy(c => c.StartMs).ToArray();
            var votes = new Dictionary<int, Dictionary<string, long>>();
            int first = 0;
            // Both timelines are chronological. Compare real overlapping
            // speech, tolerating shifted boundaries and split/joined lines.
            foreach (var row in rows.Where(c => c.SpeakerId > 0))
            {
                while (first < ranges.Length && ranges[first].EndMs <= row.StartMs) ++first;
                Dictionary<string, long> byName;
                if (!votes.TryGetValue(row.SpeakerId, out byName))
                    votes[row.SpeakerId] = byName = new Dictionary<string, long>();
                for (int i = first; i < ranges.Length && ranges[i].StartMs < row.EndMs; ++i)
                {
                    var old = ranges[i];
                    long ms = Math.Min(old.EndMs, row.EndMs) - Math.Max(old.StartMs, row.StartMs);
                    if (ms <= 0) continue;
                    long total;
                    byName.TryGetValue(old.Speaker, out total);
                    byName[old.Speaker] = total + ms;
                }
            }
            var voices = rows.Where(c => c.SpeakerId > 0).GroupBy(c => c.SpeakerId).ToArray();
            var labels = new Dictionary<int, string>();
            foreach (var voice in voices)
            {
                var best = votes[voice.Key].OrderByDescending(p => p.Value).FirstOrDefault();
                long duration = voice.Sum(c => c.EndMs - c.StartMs);
                if (best.Value > 0 && best.Value >= .60 * duration &&
                    best.Value > .60 * votes[voice.Key].Values.Sum())
                    labels[voice.Key] = best.Key;
            }
            var reserved = new HashSet<string>(manual.Select(c => c.Speaker), StringComparer.OrdinalIgnoreCase);
            Unmatched = reserved.Count - labels.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count();
            // Manual labels take precedence over a fresh self-introduction,
            // even when a different person has introduced themselves by that name.
            var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (var voice in voices)
            {
                string label;
                if (!labels.TryGetValue(voice.Key, out label))
                {
                    string original = voice.First().Speaker;
                    label = original;
                    int suffix = voice.Key;
                    while (reserved.Contains(label)) label = original + " (" + (suffix++) + ")";
                    reserved.Add(label);
                }
                int id;
                if (!ids.TryGetValue(label, out id)) ids[label] = id = voice.Key;
                foreach (var row in voice)
                {
                    changed |= row.Speaker != label || row.SpeakerId != id;
                    row.Speaker = label;
                    row.SpeakerId = id;
                }
            }
            return changed;
        }

        public void Write(TextWriter output, IEnumerable<Cue> rows)
        {
            output.WriteLine(Header);
            var names = new HashSet<string>(manual.Select(c => c.Speaker), StringComparer.OrdinalIgnoreCase);
            // Retain original anchors even on a pass with no voice separation.
            foreach (var cue in manual)
                output.WriteLine("manual\t{0}\t{1}\t{2}", cue.StartMs, cue.EndMs, cue.Speaker);
            foreach (var cue in rows.Where(Named))
                if (names.Add(cue.Speaker))
                    output.WriteLine("auto\t{0}\t{1}\t{2}", cue.StartMs, cue.EndMs, cue.Speaker);
        }

        public bool Needed(IEnumerable<Cue> rows) { return manual.Count != 0 || rows.Any(Named); }
    }
}
