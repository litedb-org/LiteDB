using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;

namespace LiteDB.Internals
{
    /// <summary>
    /// The index walk as it was before it stopped creating a node per visited position: read a whole node, copy all its
    /// links, decode its key, then compare. An oracle for the current walk on valid and on damaged pages.
    /// </summary>
    internal sealed class IndexWalkModel
    {
        private readonly Snapshot _snapshot;
        private readonly Collation _collation;
        private readonly uint _maxItems;

        internal IndexWalkModel(Snapshot snapshot, Collation collation, uint maxItems)
        {
            _snapshot = snapshot;
            _collation = collation;
            _maxItems = maxItems;
        }

        internal Node GetNode(PageAddress address) =>
            address.PageID == uint.MaxValue ? null : new Node(address, _snapshot.GetPage<IndexPage>(address.PageID).Get(address.Index));

        internal Node Find(CollectionIndex index, BsonValue value, bool sibling, int order, bool skipEqual)
        {
            var left = this.GetNode(order == Query.Ascending ? index.Head : index.Tail);
            var counter = 0ul;
            var maxItems = _maxItems + _snapshot.AdditionalTraversalItemsCount;

            for (var level = 31; level >= 0; level--)
            {
                var right = left.Link(level, order);

                while (right.IsEmpty == false)
                {
                    if (counter++ >= maxItems) throw LiteException.InvalidDatafileState($"Detected loop in Find({index.Name}, {value})");

                    var node = this.GetNode(right);
                    var diff = node.Key.CompareTo(value, _collation);

                    if (diff == order && (level > 0 || !sibling)) break;
                    if (diff == order) return node.Key.IsMinValue || node.Key.IsMaxValue ? null : node;
                    if (diff == 0 && !skipEqual) return node;

                    left = node;
                    right = node.Link(level, order);
                }
            }

            return null;
        }

        internal sealed class Node
        {
            private readonly PageAddress[] _prev;
            private readonly PageAddress[] _next;

            internal PageAddress Position { get; }
            internal byte Slot { get; }
            internal PageAddress DataBlock { get; }
            internal PageAddress NextNode { get; }
            internal BsonValue Key { get; }

            internal Node(PageAddress position, BufferSlice segment)
            {
                this.Position = position;
                this.Slot = segment.ReadByte(0);
                var levels = segment.ReadByte(1);
                this.DataBlock = segment.ReadPageAddress(2);
                this.NextNode = segment.ReadPageAddress(7);
                _prev = new PageAddress[levels];
                _next = new PageAddress[levels];

                for (var i = 0; i < levels; i++)
                {
                    _prev[i] = segment.ReadPageAddress(12 + i * 10);
                    _next[i] = segment.ReadPageAddress(17 + i * 10);
                }

                this.Key = segment.ReadIndexKey(12 + levels * 10);
            }

            internal PageAddress Link(int level, int order) => order == Query.Ascending ? _next[level] : _prev[level];

            public override string ToString() =>
                $"{this.Position} {this.Slot} {this.DataBlock} {this.NextNode} {this.Key.Type} {this.Key} {string.Join(",", _prev.Take(1).Concat(_next.Take(1)))}";
        }

        internal static string Describe(IndexNode node) => node == null ? "null" :
            $"{node.Position} {node.Slot} {node.DataBlock} {node.NextNode} {node.Key.Type} {node.Key} {(node.Levels == 0 ? "" : node.Prev[0] + "," + node.Next[0])}";

        internal static bool IsError(string outcome) => outcome.IndexOf("Exception: ", StringComparison.Ordinal) >= 0;

        /// <summary>
        /// The walk returns what the model returns, and refuses whatever the model cannot read. It reports every damage
        /// as LiteDB's own error (#2953), and also finds damage that the model does not look for.
        /// </summary>
        internal static void ShouldAgree(string actual, string expected, string because)
        {
            // A text that only its type orders is not decoded.
            if (!IsError(actual) && expected.StartsWith(typeof(System.Text.DecoderFallbackException).FullName)) return;
            if (!IsError(actual)) actual.Should().Be(expected, "{0}", because);
            else actual.Should().StartWith(typeof(LiteException).FullName + ": ", "{0}, where the model has {1}", because, expected);
        }

        /// <summary>
        /// The returned node, or the exact error
        /// </summary>
        internal static string Outcome(Func<string> action)
        {
            try
            {
                return action();
            }
            catch (Exception ex)
            {
                return ex.GetType().FullName + ": " + ex.Message;
            }
        }
    }
}
