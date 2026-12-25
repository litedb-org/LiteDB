using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// Applications wrap or fake <see cref="ILiteRepository"/>. <see cref="Repository_5_0_21"/> has exactly the
    /// members the 5.0.21 interface required, so this file compiles only while v6 requires no more.
    /// </summary>
    public class RepositoryImplementation_Tests
    {
        [Fact]
        public void An_implementation_written_for_5_0_21_needs_no_new_member()
        {
            using ILiteRepository repository = new Repository_5_0_21(new LiteRepository(":memory:"));

            repository.Insert(new Item { Id = 1, Name = "one" }).AsInt32.Should().Be(1);
            repository.Insert<Item>(new[] { new Item { Id = 2 }, new Item { Id = 3 } }).Should().Be(2);
            repository.Update(new Item { Id = 1, Name = "uno" }).Should().BeTrue();
            repository.Upsert(new Item { Id = 1, Name = "eins" }).Should().BeFalse();

            repository.SingleOrDefaultById<Item>(1).Name.Should().Be("eins");
            repository.SingleOrDefaultById<Item>(9).Should().BeNull();
        }

        [Fact]
        public void The_repository_class_takes_arrays_and_lists_on_every_target()
        {
            using var repository = new LiteRepository(":memory:");
            int inserted = repository.Insert(new[] { new Item { Id = 1 }, new Item { Id = 2 } });
            int updated = repository.Update(new List<Item> { new Item { Id = 1 } });
            int upserted = repository.Upsert(new[] { new Item { Id = 3 } });

            new[] { inserted, updated, upserted }.Should().Equal(2, 1, 1);
            repository.SingleOrDefaultById<Item>(3).Should().NotBeNull();
        }

        /// <summary>5.0.21 compiled these calls. LiteDB.AotTests compiles them, and the shapes around them, as C# 12.</summary>
        [Fact]
        public void The_repository_class_takes_collection_expressions_on_every_target()
        {
            using var repository = new LiteRepository(":memory:");
            Item a = new Item { Id = 1 }, b = new Item { Id = 2 };

            repository.Insert<Item>([a, b]).Should().Be(2);
            repository.Update<Item>([.. new[] { a, b }, new Item { Id = 9 }]).Should().Be(2);
            repository.Upsert([a, new Item { Id = 3 }]).Should().Be(1);
            repository.Upsert<Item>([]).Should().Be(0);
            repository.Query<Item>().Count().Should().Be(3);

            Item[] copy = new RepositoryItems<Item> { a, b };
            copy.Should().Equal(a, b);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void Arrays_and_lists_through_such_an_implementation_reach_its_sequence_methods()
        {
            var implementation = new Repository_5_0_21(new LiteRepository(":memory:"));
            using ILiteRepository repository = implementation;

            repository.Insert(new[] { new Item { Id = 1 }, new Item { Id = 2 } }, "named").Should().Be(2);
            repository.Insert(new List<Item> { new Item { Id = 3 } }, "named").Should().Be(1);
            repository.Update(new[] { new Item { Id = 1 } }, "named").Should().Be(1);
            repository.Update(new List<Item> { new Item { Id = 9 } }, "named").Should().Be(0);
            repository.Upsert(new[] { new Item { Id = 1 }, new Item { Id = 4 } }, "named").Should().Be(1);
            repository.Upsert(new List<Item> { new Item { Id = 5 } }, "named").Should().Be(1);

            repository.Insert<Item>([], "named").Should().Be(0);
            repository.Insert([new Item { Id = 6 }], "named").Should().Be(1);
            repository.Update<Item>([new Item { Id = 1 }], "named").Should().Be(1);
            repository.Upsert<Item>([.. new[] { new Item { Id = 1 } }], "named").Should().Be(0);

            implementation.SequenceCalls.Should().Be(10);
            repository.Query<Item>("named").Count().Should().Be(6);
        }
#endif

        public class Item
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }

        private sealed class Repository_5_0_21 : ILiteRepository
        {
            private readonly LiteRepository _inner;
            internal int SequenceCalls;

            internal Repository_5_0_21(LiteRepository inner) { _inner = inner; }

            public ILiteDatabase Database => _inner.Database;
            public BsonValue Insert<T>(T entity, string collectionName = null) => _inner.Insert(entity, collectionName);
            public int Insert<T>(IEnumerable<T> entities, string collectionName = null) { SequenceCalls++; return _inner.Insert(entities, collectionName); }
            public bool Update<T>(T entity, string collectionName = null) => _inner.Update(entity, collectionName);
            public int Update<T>(IEnumerable<T> entities, string collectionName = null) { SequenceCalls++; return _inner.Update(entities, collectionName); }
            public bool Upsert<T>(T entity, string collectionName = null) => _inner.Upsert(entity, collectionName);
            public int Upsert<T>(IEnumerable<T> entities, string collectionName = null) { SequenceCalls++; return _inner.Upsert(entities, collectionName); }
            public bool Delete<T>(BsonValue id, string collectionName = null) => _inner.Delete<T>(id, collectionName);
            public int DeleteMany<T>(BsonExpression predicate, string collectionName = null) => _inner.DeleteMany<T>(predicate, collectionName);
            public int DeleteMany<T>(Expression<Func<T, bool>> predicate, string collectionName = null) => _inner.DeleteMany(predicate, collectionName);
            public ILiteQueryable<T> Query<T>(string collectionName = null) => _inner.Query<T>(collectionName);
            public bool EnsureIndex<T>(string name, BsonExpression expression, bool unique = false, string collectionName = null) => _inner.EnsureIndex<T>(name, expression, unique, collectionName);
            public bool EnsureIndex<T>(BsonExpression expression, bool unique = false, string collectionName = null) => _inner.EnsureIndex<T>(expression, unique, collectionName);
            public bool EnsureIndex<T, K>(Expression<Func<T, K>> keySelector, bool unique = false, string collectionName = null) => _inner.EnsureIndex(keySelector, unique, collectionName);
            public bool EnsureIndex<T, K>(string name, Expression<Func<T, K>> keySelector, bool unique = false, string collectionName = null) => _inner.EnsureIndex(name, keySelector, unique, collectionName);
            public T SingleById<T>(BsonValue id, string collectionName = null) => _inner.SingleById<T>(id, collectionName);
            public List<T> Fetch<T>(BsonExpression predicate, string collectionName = null) => _inner.Fetch<T>(predicate, collectionName);
            public List<T> Fetch<T>(Expression<Func<T, bool>> predicate, string collectionName = null) => _inner.Fetch(predicate, collectionName);
            public T First<T>(BsonExpression predicate, string collectionName = null) => _inner.First<T>(predicate, collectionName);
            public T First<T>(Expression<Func<T, bool>> predicate, string collectionName = null) => _inner.First(predicate, collectionName);
            public T FirstOrDefault<T>(BsonExpression predicate, string collectionName = null) => _inner.FirstOrDefault<T>(predicate, collectionName);
            public T FirstOrDefault<T>(Expression<Func<T, bool>> predicate, string collectionName = null) => _inner.FirstOrDefault(predicate, collectionName);
            public T Single<T>(BsonExpression predicate, string collectionName = null) => _inner.Single<T>(predicate, collectionName);
            public T Single<T>(Expression<Func<T, bool>> predicate, string collectionName = null) => _inner.Single(predicate, collectionName);
            public T SingleOrDefault<T>(BsonExpression predicate, string collectionName = null) => _inner.SingleOrDefault<T>(predicate, collectionName);
            public T SingleOrDefault<T>(Expression<Func<T, bool>> predicate, string collectionName = null) => _inner.SingleOrDefault(predicate, collectionName);
            public void Dispose() => _inner.Dispose();
        }
    }
}
