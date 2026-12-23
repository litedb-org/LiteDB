using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Database
{
    [CollectionDefinition(GlobalMapperCollection.Name, DisableParallelization = true)]
    public class GlobalMapperCollection
    {
        public const string Name = "BsonMapper.Global";
    }

    [Collection(GlobalMapperCollection.Name)]
    public class MapperOwnership_Tests
    {
        private sealed class Row
        {
            public int Id { get; set; }

            public string Name { get; set; }
        }

        private sealed class CustomMapper : BsonMapper
        {
            protected override MemberInfo GetIdMember(IEnumerable<MemberInfo> members) =>
                members.Single(x => x.Name == nameof(Row.Name));
        }

        [Fact]
        public void Mapperless_database_keeps_a_derived_global_mapper_and_its_overrides()
        {
            var original = BsonMapper.Global;
            var global = new CustomMapper();
            BsonMapper.Global = global;
            try
            {
                using var database = new LiteDatabase(":memory:");

                database.Mapper.Should().BeSameAs(global);
                database.GetCollection<Row>("rows").Insert(new Row { Id = 1, Name = "key" });
                database.GetCollection("rows").FindById("key")["Id"].AsInt32.Should().Be(1);
            }
            finally
            {
                BsonMapper.Global = original;
            }
        }

        [Fact]
        public void Mapperless_database_requires_a_global_mapper()
        {
            var original = BsonMapper.Global;
            BsonMapper.Global = null;
            try
            {
                Action open = () => new LiteDatabase(":memory:").Dispose();
                open.Should().Throw<InvalidOperationException>().WithMessage("*BsonMapper.Global*");
                using var explicitMapper = new LiteDatabase(":memory:", new BsonMapper());
            }
            finally
            {
                BsonMapper.Global = original;
            }
        }

        [Fact]
        public void Shared_delimiter_regex_keeps_each_mappers_resolver_and_persisted_field_names_independent()
        {
            using var file = new TempFile();
            var underscore = new BsonMapper().UseLowerCaseDelimiter('_');
            var hyphen = new BsonMapper().UseLowerCaseDelimiter('-');
            hyphen.ToDocument(new DelimitedRow { Id = 9, SomeName = "other" }).ContainsKey("some-name").Should().BeTrue();
            using (var db = new LiteDatabase(file.Filename, underscore))
            {
                var rows = db.GetCollection<DelimitedRow>("rows");
                rows.Insert(new DelimitedRow { Id = 1, SomeName = "kept" });
                rows.EnsureIndex(row => row.SomeName);
            }
            using var reopened = new LiteDatabase(file.Filename, new BsonMapper().UseLowerCaseDelimiter('_'));
            reopened.GetCollection<DelimitedRow>("rows").FindOne(row => row.SomeName == "kept").Id.Should().Be(1);
            reopened.GetCollection("rows").FindById(1)["some_name"].AsString.Should().Be("kept");
        }

        private sealed class DelimitedRow
        {
            public int Id { get; set; }

            public string SomeName { get; set; }
        }

        [Fact]
        public void Explicit_mapper_is_the_database_mapper()
        {
            var mapper = new BsonMapper();

            using var database = new LiteDatabase(":memory:", mapper);

            database.Mapper.Should().BeSameAs(mapper);
            database.Context.Mapper.Should().BeSameAs(mapper);
        }

        [Fact]
        public void Owned_collections_and_queries_share_the_database_context()
        {
            var mapper = new BsonMapper();
            using var database = new LiteDatabase(":memory:", mapper);

            var collection = (LiteCollection<Row>)database.GetCollection<Row>("rows");
            var included = (LiteCollection<Row>)collection.Include(x => x.Name);
            var query = (LiteQueryable<Row>)collection.Query();
            var projection = (LiteQueryable<string>)query.Select(x => x.Name);

            collection.Context.Should().BeSameAs(database.Context);
            included.Context.Should().BeSameAs(database.Context);
            query.Context.Should().BeSameAs(database.Context);
            projection.Context.Should().BeSameAs(database.Context);
            collection.Context.Mapper.Should().BeSameAs(mapper);
        }
    }
}
