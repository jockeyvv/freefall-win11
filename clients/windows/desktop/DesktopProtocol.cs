using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;

namespace Freefall.Desktop
{
    internal sealed class DesktopMessage
    {
        private readonly Dictionary<string, object> fields;

        internal DesktopMessage(Dictionary<string, object> fields) { this.fields = fields; }

        internal string Type { get { return Get("type"); } }

        internal string Get(string name)
        {
            object value;
            return fields.TryGetValue(name, out value) ? value as string : null;
        }

        internal double? Countdown
        {
            get
            {
                object value;
                if (!fields.TryGetValue("countdown_s", out value)) return null;
                if (!(value is decimal || value is int || value is long || value is double)) return null;
                var seconds = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return double.IsNaN(seconds) || double.IsInfinity(seconds) ? (double?)null : seconds;
            }
        }
    }

    internal static class DesktopProtocol
    {
        internal static DesktopMessage Decode(string line)
        {
            try
            {
                var fields = new JavaScriptSerializer().DeserializeObject(line) as Dictionary<string, object>;
                if (fields == null) return null;
                var message = new DesktopMessage(fields);
                return string.IsNullOrEmpty(message.Type) ? null : message;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        internal static string Encode(string type, string key = null, object value = null, bool? approved = null)
        {
            var fields = new Dictionary<string, object> { { "type", type } };
            if (key != null) fields.Add(key, value);
            if (approved.HasValue) fields.Add("approved", approved.Value);
            return new JavaScriptSerializer().Serialize(fields);
        }

        internal static string EncodeTask(string text, string context)
        {
            var fields = new Dictionary<string, object> { { "type", "task" }, { "text", text } };
            if (!string.IsNullOrWhiteSpace(context)) fields.Add("context", context);
            return new JavaScriptSerializer().Serialize(fields);
        }

        // Windows 传递的是完整命令行。按参数解析规则转义，密钥与正文则始终走独立通道。
        internal static string QuoteArgument(string value)
        {
            var quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (var character in value)
            {
                if (character == '\\') { slashes++; continue; }
                if (character == '"') quoted.Append('\\', slashes + 1);
                quoted.Append('\\', slashes);
                quoted.Append(character);
                slashes = 0;
            }
            quoted.Append('\\', slashes * 2);
            return quoted.Append('"').ToString();
        }

        internal static string Redact(string text, IEnumerable<string> secrets)
        {
            foreach (var secret in secrets)
                if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "[已隐藏]");
            return text;
        }
    }

    internal sealed class Approval
    {
        private readonly double? deadline;
        private readonly Func<double> elapsed;
        private bool closed;

        internal Approval(double? seconds, Func<double> elapsed)
        {
            this.elapsed = elapsed;
            deadline = seconds.HasValue ? elapsed() + seconds.Value : (double?)null;
        }

        internal double? Remaining { get { return deadline - elapsed(); } }

        // 取单次结果时重新读单调时钟，避免 UI 线程延迟导致过期批准。
        internal bool Complete(bool approved)
        {
            if (closed) return false;
            closed = true;
            return approved && (!deadline.HasValue || Remaining > 0);
        }
    }
}
