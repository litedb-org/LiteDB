using System.Globalization;
using System.IO;
using Xunit;

namespace LiteDB.Tests.Issues
{
    public class Issue3150_Tests
    {
        [Fact]
        public void NameResolvers_ShouldWork_WhenInvariantGlobalizationIsEnabled()
        {
            var camelCase = new BsonMapper().UseCamelCase();
            var lowerCaseDelimiter = new BsonMapper().UseLowerCaseDelimiter();

            Assert.Equal("isActive", camelCase.ResolveFieldName("IsActive"));
            Assert.Equal("is_active", lowerCaseDelimiter.ResolveFieldName("IsActive"));
        }

        [Fact]
        public void UseCamelCase_ShouldBeCultureInvariant_AndReadLegacyTurkishFieldNames()
        {
            var originalCulture = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
                var mapper = new BsonMapper().UseCamelCase();
                var document = mapper.ToDocument(new Account { IsActive = true, UserId = "active" });

                Assert.True(document.ContainsKey("isActive"));
                Assert.True(document.ContainsKey("userId"));

                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                var crossCulture = new BsonMapper().UseCamelCase();
                var result = crossCulture.ToObject<Account>(new BsonDocument
                {
                    ["\u0131sActive"] = true,
                    ["userId"] = "legacy"
                });

                Assert.True(result.IsActive);
                Assert.Equal("legacy", result.UserId);
                Assert.True(crossCulture.ToObject<ConstructorAccount>(new BsonDocument
                {
                    ["\u0131sActive"] = true
                }).IsActive);

                using var db = new LiteDatabase(new MemoryStream(), mapper);
                var collection = db.GetCollection<Account>("accounts");
                collection.Insert(new Account { IsActive = true });
                Assert.Single(collection.Find("$.isActive = true"));

                db.GetCollection("accounts").Insert(new BsonDocument
                {
                    ["_id"] = 2,
                    ["\u0131sActive"] = true
                });
                Assert.True(collection.FindById(2).IsActive);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [Fact]
        public void UseLowerCaseDelimiter_ShouldBeCultureInvariant_AndReadLegacyTurkishFieldNames()
        {
            var originalCulture = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
                var mapper = new BsonMapper().UseLowerCaseDelimiter();
                var document = mapper.ToDocument(new Account { IsActive = true, UserId = "active" });

                Assert.True(document.ContainsKey("is_active"));
                Assert.True(document.ContainsKey("user_id"));

                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                var crossCulture = new BsonMapper().UseLowerCaseDelimiter();
                var result = crossCulture.ToObject<Account>(new BsonDocument
                {
                    ["is_active"] = true,
                    ["user_\u0131d"] = "legacy"
                });

                Assert.True(result.IsActive);
                Assert.Equal("legacy", result.UserId);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [Fact]
        public void LegacyFieldName_ShouldNotOverrideAnotherMappedMember()
        {
            var mapper = new BsonMapper().UseCamelCase();
            var document = mapper.ToDocument(new AliasCollisionAccount
            {
                Item = null,
                Other = "other"
            });

            var result = mapper.ToObject<AliasCollisionAccount>(document);

            Assert.Null(result.Item);
            Assert.Equal("other", result.Other);
        }

        [Fact]
        public void LegacyFieldNameProvider_ShouldSupplyCustomAliases()
        {
            var mapper = new BsonMapper().UseCamelCase();
            mapper.ResolveFieldName = name => "field_" + name;
            mapper.ResolveLegacyFieldNames = name => new[] { "compat_" + name };

            var result = mapper.Clone().ToObject<Account>(new BsonDocument
            {
                ["compat_IsActive"] = true
            });

            Assert.True(result.IsActive);
        }

        [Fact]
        public void LegacyFieldName_ShouldNotBeAppliedToIdMembers()
        {
            var mapper = new BsonMapper().UseCamelCase();
            var result = mapper.ToObject<Account>(new BsonDocument
            {
                ["\u0131d"] = 42
            });

            Assert.Equal(0, result.Id);
        }

#if !NETFRAMEWORK
        [Fact]
        public void LegacyTurkishSystemIndexFieldNames_ShouldDeserialize()
        {
            var mapper = new BsonMapper().UseLowerCaseDelimiter();
            var document = new BsonDocument
            {
                ["value"] = 4,
                ["\u0131s_from_end"] = true
            };

            Assert.Equal(System.Index.FromEnd(4), mapper.Deserialize<System.Index>(document));
        }
#endif

        public class Account
        {
            public int Id { get; set; }

            public bool IsActive { get; set; }

            public string UserId { get; set; }
        }

        public class ConstructorAccount
        {
            public bool IsActive { get; }

            public ConstructorAccount(bool isActive)
            {
                IsActive = isActive;
            }
        }

        public class AliasCollisionAccount
        {
            public int Id { get; set; }

            public string Item { get; set; }

            [BsonField("\u0131tem")]
            public string Other { get; set; }
        }
    }
}
