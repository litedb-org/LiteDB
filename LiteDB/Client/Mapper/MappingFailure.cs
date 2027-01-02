using System;
using System.Collections.Generic;

namespace LiteDB
{
    /// <summary>
    /// The members a mapping error passed through. Members are also added after the exception was created, while the
    /// failed call still occupies most of the stack; the text for those is built when it is read.
    /// </summary>
    internal sealed class MappingFailure
    {
        internal const string Serializing = "serializing";
        private const string UnsupportedMemberHint = " Use BsonIgnore or RegisterType for unsupported members.";
        private const string PathSeparator = " > ";

        // innermost member first
        private readonly List<string> _path;
        private readonly string _source;

        public MappingFailure(string action, string source)
        {
            this.Action = action;
            _source = source;
            _path = new List<string>();
        }

        public MappingFailure(MappingFailure nested)
        {
            this.Action = nested.Action;
            _source = nested._source;
            _path = new List<string>(nested._path);
        }

        public string Action { get; }

        public int Depth => _path.Count;

        /// <summary>Members were added since the exception took its message.</summary>
        public bool IsExtended { get; private set; }

        public void AddOuter(string member)
        {
            _path.Add(member);
            this.IsExtended = true;
        }

        /// <summary>The message of a new exception.</summary>
        public string CreateMessage(Exception cause)
        {
            this.IsExtended = false;
            return this.Describe(cause);
        }

        public string Describe(Exception cause)
        {
            // a LiteException explains itself (depth limit, type not assignable); anything else is an unmappable member
            var hint = this.Action == Serializing && !(cause is LiteException) ? UnsupportedMemberHint : "";

            return "Error " + this.Action + " '" + this.FormatPath() + "'" + (_source == null ? "" : " from " + _source) + ": " +
                AsSentence(cause.Message) + hint;
        }

        /// <summary>
        /// "Node.Next > Node.Next > Node.Next" says nothing three times: repeated steps are counted instead.
        /// </summary>
        private string FormatPath()
        {
            var steps = new List<string>();

            for (var i = _path.Count - 1; i >= 0;)
            {
                var run = 1;

                while (i - run >= 0 && _path[i - run] == _path[i]) run++;

                steps.Add(run == 1 ? _path[i] : _path[i] + " (x" + run + ")");
                i -= run;
            }

            return string.Join(PathSeparator, steps);
        }

        private static string AsSentence(string text)
        {
            text = (text ?? "").Trim();

            return text.Length == 0 || ".!?".IndexOf(text[text.Length - 1]) >= 0 ? text : text + ".";
        }
    }
}
