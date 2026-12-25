using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// An index entry without its document
    /// </summary>
    internal sealed class LossV7
    {
        public IndexNodeV7 Node;
        public bool Primary;
        public string Reason;
        public Exception Error;

        // another index led to the document
        public bool IsFound;

        // the reason is the same for all entries that lead to the data page
        public bool IsPageLoss;

        private const int ITEMS_PER_REPORT = 100;

        // the key of another index does not tell which document it was
        private const string OTHER_INDEX = ". These are not entries of the _id index: another entry can have led to the document";

        public static void Report(List<LossV7> losses, string collection, ReportV7 report)
        {
            foreach (var loss in losses.Where(x => x.IsPageLoss == false && x.IsFound == false))
            {
                var address = loss.Node.DataBlock;
                var message = loss.Error == null ?
                    $"The document of {Describe(loss.Node, loss.Primary)} was not found at {address}: {loss.Reason}{(loss.Primary ? "" : OTHER_INDEX)}" :
                    $"The document of {Describe(loss.Node, loss.Primary)} at {address} cannot be read: {loss.Reason}";

                report.Add(collection, address.PageID, PageType.Data, message, loss.Error);
            }

            foreach (var group in losses.Where(x => x.IsPageLoss && x.IsFound == false).GroupBy(x => new { x.Node.DataBlock.PageID, x.Reason }))
            {
                foreach (var part in Split(group))
                {
                    var names = part.Select(x => $"{x.Node.DataBlock} for {Describe(x.Node, x.Primary)}");

                    report.Add(collection, group.Key.PageID, PageType.Data, $"{part.Count} document(s) of collection `{collection}` were not found on page {group.Key.PageID}, because {group.Key.Reason}: {string.Join(", ", names)}{(part.Exists(x => x.Primary) ? "" : OTHER_INDEX)}");
                }
            }
        }

        /// <summary>
        /// Split a list into parts for one report each, so that no report gets too large
        /// </summary>
        public static IEnumerable<List<T>> Split<T>(IEnumerable<T> items)
        {
            var part = new List<T>();

            foreach (var item in items)
            {
                part.Add(item);

                if (part.Count < ITEMS_PER_REPORT) continue;

                yield return part;
                part = new List<T>();
            }

            if (part.Count > 0) yield return part;
        }

        public static string Describe(IndexNodeV7 node, bool primary)
        {
            var key = node.ReadKey();

            return $"index entry {node.Position}" + (key is null ? " (unreadable key)" : primary ? $" (_id {ReportV7.Shorten(key)})" : $" (key {ReportV7.Shorten(key)})");
        }
    }
}
