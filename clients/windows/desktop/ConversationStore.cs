using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Freefall.Desktop
{
    internal sealed class ConversationTurn
    {
        public string Prompt { get; set; }
        public string Reply { get; set; }
        public string ExecutionLog { get; set; }
        public string State { get; set; }
        public int Steps { get; set; }
        public DateTime CreatedUtc { get; set; }

        internal void AddReply(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!string.IsNullOrEmpty(Reply) && (Reply == text || Reply.EndsWith("\n\n" + text, StringComparison.Ordinal))) return;
            Reply = string.IsNullOrEmpty(Reply) ? text : Reply + "\n\n" + text;
        }

        internal void AddLog(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            Steps++;
            ExecutionLog += DateTime.Now.ToString("HH:mm:ss") + "  " + text + Environment.NewLine;
            // Keep the most recent diagnostic lines if an exceptionally long task runs.
            const int limit = 24000;
            if (ExecutionLog.Length > limit)
            {
                var start = ExecutionLog.IndexOf('\n', ExecutionLog.Length - limit);
                ExecutionLog = "（较早的执行记录已截断）" + Environment.NewLine + ExecutionLog.Substring(start < 0 ? ExecutionLog.Length - limit : start + 1);
            }
        }
    }

    internal sealed class Conversation
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public DateTime UpdatedUtc { get; set; }
        public List<ConversationTurn> Turns { get; set; }

        internal string Draft = string.Empty;

        public override string ToString() { return Title; }

        internal static Conversation Create()
        {
            return new Conversation { Id = Guid.NewGuid().ToString("N"), Title = "新会话", UpdatedUtc = DateTime.UtcNow,
                Turns = new List<ConversationTurn>() };
        }

        internal ConversationTurn Begin(string prompt)
        {
            if (Turns.Count == 0)
            {
                var title = string.Join(" ", prompt.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
                Title = Shorten(title, 28);
            }
            var turn = new ConversationTurn { Prompt = prompt, Reply = string.Empty, ExecutionLog = string.Empty, State = "running",
                CreatedUtc = DateTime.UtcNow };
            Turns.Add(turn);
            UpdatedUtc = DateTime.UtcNow;
            return turn;
        }

        internal string Context()
        {
            // The brain's memory.set context is limited to 2,000 Unicode code points.
            // Keep the newest completed exchanges, with both the request and outcome.
            var blocks = new List<string>();
            var used = 0;
            for (var i = Turns.Count - 1; i >= 0 && blocks.Count < 6; i--)
            {
                var turn = Turns[i];
                if (turn.State == "running") continue;
                var block = "Earlier user request: " + Shorten(turn.Prompt, 300) +
                    "\nEarlier model reply: " + Shorten(turn.Reply, 500) + "\nOutcome: " + turn.State;
                if (used + block.Length + 2 > 1900) break;
                blocks.Insert(0, block);
                used += block.Length + 2;
            }
            return string.Join("\n\n", blocks);
        }

        private static string Shorten(string text, int length)
        {
            if (string.IsNullOrWhiteSpace(text)) return "(no reply)";
            if (text.Length <= length) return text;
            var end = char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
            return text.Substring(0, end) + "…";
        }
    }

    internal sealed class ConversationStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Freefall.Desktop.Conversation.v1");
        private readonly string directory;
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        internal ConversationStore(string directory) { this.directory = directory; }

        internal static ConversationStore ForCurrentUser()
        {
            var fixtureDirectory = Environment.GetEnvironmentVariable("FREEFALL_DESKTOP_TEST_CONVERSATIONS");
            if (Environment.GetEnvironmentVariable("FREEFALL_DESKTOP_SMOKE") == "1" && Path.IsPathRooted(fixtureDirectory ?? string.Empty))
                return new ConversationStore(fixtureDirectory);
            return new ConversationStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Freefall Desktop", "conversations"));
        }

        internal List<Conversation> Load()
        {
            var result = new List<Conversation>();
            if (!Directory.Exists(directory)) return result;
            foreach (var path in Directory.GetFiles(directory, "*.dat"))
            {
                try
                {
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                    try
                    {
                        var conversation = serializer.Deserialize<Conversation>(Encoding.UTF8.GetString(plain));
                        Guid id;
                        if (conversation == null || !Guid.TryParseExact(conversation.Id, "N", out id) ||
                            Path.GetFileNameWithoutExtension(path) != conversation.Id || conversation.Turns == null ||
                            conversation.Turns.Any(turn => turn == null)) continue;
                        foreach (var turn in conversation.Turns)
                            if (turn.State == "running") turn.State = "interrupted";
                        result.Add(conversation);
                    }
                    finally { Array.Clear(plain, 0, plain.Length); }
                }
                catch (Exception error)
                {
                    // A damaged conversation must not keep the rest of the history from opening.
                    if (!(error is IOException || error is UnauthorizedAccessException || error is CryptographicException ||
                        error is ArgumentException || error is InvalidOperationException)) throw;
                }
            }
            return result.OrderByDescending(c => c.UpdatedUtc).ToList();
        }

        internal void Save(Conversation conversation)
        {
            Guid id;
            if (!Guid.TryParseExact(conversation.Id, "N", out id)) throw new ArgumentException("Invalid conversation ID");
            if (conversation.Turns.Count == 0) return;
            Directory.CreateDirectory(directory);
            var plain = Encoding.UTF8.GetBytes(serializer.Serialize(conversation));
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(plain, 0, plain.Length); }
            var path = Path.Combine(directory, conversation.Id + ".dat");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, encrypted);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
