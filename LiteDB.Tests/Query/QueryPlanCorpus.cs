using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LiteDB.Engine;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// A fixed set of collections and queries, and a one-line description of the plan each query gets.
    /// </summary>
    internal static class QueryPlanCorpus
    {
        internal const string Collection = "rows";

        // Creation order matters: equally cheap indexes are decided by it.
        internal static readonly string[][] IndexSets =
        {
            new string[0],
            new[] { "Age" },
            new[] { "Name", "Age" },
            new[] { "Age", "Name" },
            new[] { "!Age", "Name" },
            new[] { "Name", "!Age" },
            new[] { "Age", "Age", "Name", "Name" },
            new[] { "Tags[*]", "Age" },
            new[] { "UPPER(Name)", "Name" },
            new[] { "Address.City", "Address", "Customer", "Customer.Name" },
            new[] { "Age", "Name", "Address.City", "Customer.Name" },
            new[] { "Score", "Age", "Name", "Address.City", "Tags[*]", "UPPER(Name)" }
        };

        internal static readonly string[] Predicates =
        {
            "", "_id = 5", "_id > 5", "_id IN [1,2]", "_id = 5 AND Age = 5", "Age = 5 AND _id = 5",
            "Age = 5", "5 = Age", "age = 5", "Age != 5", "Age > 5", "5 < Age", "Age >= 5", "Age < 5", "Age <= 5",
            "Age BETWEEN 1 AND 5", "Age IN [1,2]", "Age IN 5", "Age > 1 AND Age < 9", "Age > 1 AND Age < 9 AND Name = 'x'",
            "Age > 9 AND Age < 1", "Age = 1 OR Age = 2", "(Age = 1 OR Age = 2) AND Age > 0", "Age < 1 OR Age > 5",
            "(Age < 3 OR Age > 5) AND (Age < 9 OR Age = 20)", "Age = 1 OR Name = 'x'",
            "(Name = 'a' AND Age = 1) OR (Name = 'a' AND Age = 2)", "(Age = 1 AND Name = 'a') OR (Age = 1 AND Name = 'b')",
            "Name = 'x'", "Name = 'x' AND Age = 5", "Age = 5 AND Name = 'x'", "Age > 5 AND Name > 'x'", "Name > 'x' AND Age > 5",
            "Age > 5 AND Score > 5", "Score > 5 AND Age > 5", "Name LIKE 'a%'", "Name LIKE '%a'", "UPPER(Name) = 'X'",
            "UPPER(Name) = 'X' AND Name = 'x'", "Tags[*] ANY = 'x'", "Tags[*] ALL = 'x'", "Tags[*] ANY IN ['x','y']",
            "[1,2] ANY = Age", "[1,2] ANY = Age AND Name = 'x'", "Address.City = 'x'", "address.city = 'x'",
            "Address.City = 'x' AND Age > 1", "Customer.Name = 'x'", "Missing = 1", "Age = Score", "Age = 2 + 3", "Age + 1 = 5",
            "1 = 1", "1 = 0", "Age = 5 AND 1 = 1", "Age = 5 AND 1 = 0", "(Age = 5) = true", "Age = @0", "Age = @0 AND Name = @1",
            "Age IN @2", "@2 ANY = Age", "Age = YEAR(NOW()) - YEAR(NOW())", "Age > 1 / 0"
        };

        private static readonly string[] Selects =
        {
            "$", "_id", "Age", "Name", "{ a: Name, b: Address.City }", "{ i: _id, a: Age }", "UPPER(Name)"
        };

        private static readonly string[] Orders =
        {
            "", "Age", "-Age", "-_id", "Name,-Age", "Age,Name", "UPPER(Name)", "Address.City", "Missing"
        };

        private static readonly string[] Includes = { "Customer", "Address", "Items[*]", "Customer,Address" };

        internal static LiteDatabase Open(string[] indexes)
        {
            var db = new LiteDatabase(new ConnectionString { Filename = ":memory:", Collation = Collation.Binary });
            var rows = db.GetCollection(Collection);
            rows.Insert(new BsonDocument
            {
                ["_id"] = 1, ["Name"] = "x", ["Age"] = 5, ["Score"] = 7, ["Tags"] = new BsonArray("x", "y"),
                ["Address"] = new BsonDocument { ["City"] = "x" }
            });
            for (var i = 0; i < indexes.Length; i++)
            {
                rows.EnsureIndex("i" + i, indexes[i].TrimStart('!'), indexes[i].StartsWith("!"));
            }
            return db;
        }

        /// <summary>
        /// Every predicate alone, and every shape with and without a filter on the two richest index sets.
        /// The exhaustive form combines everything.
        /// </summary>
        internal static IEnumerable<KeyValuePair<string, Func<Query>>> Queries(string[] indexes, bool exhaustive)
        {
            foreach (var predicate in Predicates)
            {
                foreach (var shape in Shapes())
                {
                    if (!exhaustive && shape.Key != "" &&
                        (Array.IndexOf(IndexSets, indexes) < IndexSets.Length - 2 || (predicate != "" && predicate != "Age = 5"))) continue;
                    yield return new KeyValuePair<string, Func<Query>>(predicate + " |" + shape.Key, () =>
                    {
                        var query = shape.Value();
                        if (predicate.Length > 0) query.Where.Add(Parse(predicate));
                        return query;
                    });
                }
            }
            yield return new KeyValuePair<string, Func<Query>>("two WHERE entries |", () =>
            {
                var query = new Query();
                query.Where.Add(Parse("Name = 'x'"));
                query.Where.Add(Parse("Age = 5"));
                return query;
            });
            yield return new KeyValuePair<string, Func<Query>>("one expression twice |", () =>
            {
                var query = new Query();
                var predicate = Parse("Age > 5");
                query.Where.Add(predicate);
                query.Where.Add(Parse("Name = 'x'"));
                query.Where.Add(predicate);
                return query;
            });
        }

        private static IEnumerable<KeyValuePair<string, Func<Query>>> Shapes()
        {
            foreach (var select in Selects)
                foreach (var order in Orders)
                    yield return Shape((select == "$" ? "" : " SELECT " + select) + (order == "" ? "" : " ORDER " + order), query =>
                    {
                        query.Select = Parse(select);
                        AddOrder(query, order);
                    });
            foreach (var include in Includes)
                foreach (var order in new[] { "", "Customer.Name", "Address.City", "Age" })
                    yield return Shape(" INCLUDE " + include + (order == "" ? "" : " ORDER " + order), query =>
                    {
                        foreach (var path in include.Split(',')) query.Includes.Add(Parse(path));
                        AddOrder(query, order);
                    });
            foreach (var group in new[] { "Age", "Name", "UPPER(Name)", "Address.City" })
                foreach (var order in new[] { "", "Age" })
                    foreach (var having in new[] { null, "COUNT(*) > 1" })
                        yield return Shape(" GROUP " + group + (order == "" ? "" : " ORDER " + order) + (having == null ? "" : " HAVING"), query =>
                        {
                            query.GroupBy = Parse(group);
                            query.Select = Parse("{ k: @key, n: COUNT(*), s: SUM(*.Score) }");
                            query.Having = having == null ? null : Parse(having);
                            AddOrder(query, order);
                        });
            // The grouped shapes above load whole documents. Here only HAVING, or only the include, needs a field.
            foreach (var group in new[] { "Age", "Name" })
                yield return Shape(" GROUP " + group + " SELECT @key HAVING SUM(*.Score)", query =>
                {
                    query.GroupBy = Parse(group);
                    query.Select = Parse("@key");
                    query.Having = Parse("SUM(*.Score) > 9");
                });
            yield return Shape(" SELECT Name INCLUDE Customer", query =>
            {
                query.Select = Parse("Name");
                query.Includes.Add(Parse("Customer"));
            });
            yield return Shape(" SELECT COUNT(*)", query => query.Select = Parse("COUNT(*)"));
            yield return Shape(" SELECT ANY(*._id)", query => query.Select = Parse("{ x: ANY(*._id) }"));
            yield return Shape(" SELECT MAX(*.Age)", query => query.Select = Parse("MAX(*.Age)"));
            yield return Shape(" FOR UPDATE", query => query.ForUpdate = true);
            yield return Shape(" LIMIT", query => { query.Limit = 3; query.Offset = 2; });
        }

        private static KeyValuePair<string, Func<Query>> Shape(string name, Action<Query> apply) =>
            new KeyValuePair<string, Func<Query>>(name, () =>
            {
                var query = new Query();
                apply(query);
                return query;
            });

        private static void AddOrder(Query query, string order)
        {
            foreach (var path in order.Split(',').Where(x => x.Length > 0))
                query.OrderBy.Add(new QueryOrder(Parse(path.TrimStart('-')), path[0] == '-' ? Query.Descending : Query.Ascending));
        }

        private static BsonExpression Parse(string source) => BsonExpression.Create(source, new BsonDocument
        {
            ["0"] = 5, ["1"] = "x", ["2"] = new BsonArray(3, 1), ["key"] = BsonValue.Null
        });

        /// <summary>
        /// Run an action with the pieces the engine gives to the planner.
        /// </summary>
        internal static void WithSnapshot(LiteDatabase db, Action<Snapshot, Collation> action)
        {
            var monitor = Engine(db).GetMonitor();
            var transaction = monitor.GetTransaction(true, true, out _);
            try { action(transaction.CreateSnapshot(LockMode.Read, Collection, false), db.Collation); }
            finally { monitor.ReleaseTransaction(transaction); }
        }

        internal static LiteEngine Engine(LiteDatabase db) => (LiteEngine)typeof(LiteDatabase)
            .GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(db);

        /// <summary>
        /// EXPLAIN output plus the planner decisions it leaves out.
        /// </summary>
        internal static string Describe(Snapshot snapshot, Query query, Collation collation)
        {
            QueryPlan plan;
            try { plan = new QueryOptimization(snapshot, query, null, collation).ProcessQuery(); }
            catch (Exception exception) { return exception.GetType().Name + ": " + exception.Message; }
            var text = new List<string>
            {
                plan.Index.ToString(), plan.IndexExpression, "cost " + plan.IndexCost
            };
            if (plan.Index.Order != Query.Ascending) text.Add("desc");
            if (plan.Index.SingleKeyPerDocument) text.Add("single");
            if (plan.IsIndexKeyOnly) text.Add("keyOnly");
            if (plan.UseIndexAggregate) text.Add("indexAggregate");
            if (plan.RowAggregate != null) text.Add("rowAggregate");
            if (plan.BorrowedFilter != null) text.Add("bFilter");
            if (plan.BorrowedOrderBy != null) text.Add("bOrder");
            if (plan.BorrowedProjection != null) text.Add("bSelect");
            text.Add("fields " + (plan.Fields.Count == 0 ? "$" : string.Join(",", plan.Fields)));
            Add(text, "filters", plan.Filters.Select(x => x.Source));
            Add(text, "before", plan.IncludeBefore.Select(x => x.Source));
            Add(text, "after", plan.IncludeAfter.Select(x => x.Source));
            Add(text, "sort", plan.OrderBy?.Segments.Select(x => x.Expression.Source + " " + x.Order));
            if (plan.GroupBy != null) text.Add("group " + plan.GroupBy.Expression.Source);
            Add(text, "groupSort", plan.GroupBy?.OrderBy?.Segments.Select(x => x.Expression.Source + " " + x.Order));
            return string.Join(" | ", text);
        }

        private static void Add(List<string> text, string name, IEnumerable<string> items)
        {
            var joined = items == null ? "" : string.Join("; ", items);
            if (joined.Length > 0) text.Add(name + " " + joined);
        }
    }
}
