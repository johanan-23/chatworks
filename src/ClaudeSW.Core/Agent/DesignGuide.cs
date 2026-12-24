using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClaudeSW.Core.Agent
{
    // Read once. Only the requested section enters the conversation.
    public static class DesignGuide
    {
        private static readonly Dictionary<string, string> Sections = Load();
        public static IEnumerable<string> Topics => Sections.Keys;

        public static string Read(string topic) => Sections.TryGetValue(topic, out var text)
            ? text : throw new ToolException("Unknown design topic.");

        private static Dictionary<string, string> Load()
        {
            using var reader = new StreamReader(typeof(DesignGuide).Assembly.GetManifestResourceStream("DesignIntent.md"));
            return reader.ReadToEnd().Replace("\r", "").Split(new[] { "\n## " }, StringSplitOptions.None)
                .Skip(1).Select(section => section.Split(new[] { '\n' }, 2))
                .ToDictionary(pair => pair[0].Trim(), pair => pair[1].Trim());
        }
    }
}
