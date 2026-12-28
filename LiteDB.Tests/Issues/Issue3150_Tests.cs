using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
            Assert.Equal("\u0131sActive", camelCase.ResolveLegacyFieldNames("IsActive").Single());
            Assert.Equal("\u0131s_active", lowerCaseDelimiter.ResolveLegacyFieldNames("IsActive").Single());
            Assert.Equal("\u0131sActive", new BsonMapper().UseLegacyTurkishCamelCase().ResolveFieldName("IsActive"));
            Assert.Equal("\u0131s_active", new BsonMapper().UseLegacyTurkishLowerCaseDelimiter().ResolveFieldName("IsActive"));
        }

        [Fact]
        public void UseCamelCase_ShouldBeCultureInvariant_AndReadLegacyTurkishFieldNames()
        {
            var originalCulture = CultureInfo.CurrentCulture;

            try
            {
                if (TurkishCulture != null) CultureInfo.CurrentCulture = TurkishCulture;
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

                db.GetCollection("accounts").Insert(new BsonDocument
                {
                    ["_id"] = 2,
                    ["\u0131sActive"] = true,
                    ["\u0131dentity"] = "legacy",
                    ["\u0131mageUrl"] = "image"
                });
                var legacy = collection.FindById(2);
                Assert.True(legacy.IsActive);
                Assert.Equal("legacy", legacy.Identity);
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
                if (TurkishCulture != null) CultureInfo.CurrentCulture = TurkishCulture;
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
        public void LegacyFieldNames_ShouldBeCachedAcrossDocuments()
        {
            var calls = 0;
            var mapper = new BsonMapper().UseCamelCase();
            mapper.ResolveLegacyFieldNames = name =>
            {
                calls++;
                return new[] { "\u0131" + name.Substring(1) };
            };
            var empty = new BsonDocument();

            mapper.ToObject<AliasLookupAccount>(empty);
            var firstCount = calls;
            mapper.ToObject<AliasLookupAccount>(empty);

            Assert.Equal(2, firstCount);
            Assert.Equal(firstCount, calls);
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

        [Fact]
        public void SystemIndex_LegacyAliasOwnedByOtherField_ShouldBeIgnored()
        {
            var mapper = new BsonMapper
            {
                ResolveFieldName = name => name == "Value" ? "value" :
                    name == "IsFromEnd" ? "isFromEnd" : name,
                ResolveLegacyFieldNames = name => name == "Value" ? new[] { "isFromEnd" } : null
            };
            var document = new BsonDocument
            {
                ["Value"] = 3,
                ["isFromEnd"] = true
            };

            Assert.Equal(System.Index.FromEnd(3), mapper.Deserialize<System.Index>(document));
        }
#endif

        [Fact]
        public void LegacyFieldNameMigration_ShouldRewriteDocumentsAndRebuildIndexesAtomically()
        {
            using var file = new TempFile();
            using (var legacyDb = new LiteDatabase(file.Filename, new BsonMapper().UseLegacyTurkishCamelCase()))
            {
                var legacyCollection = legacyDb.GetCollection<Account>("accounts");
                legacyCollection.EnsureIndex("identity", x => x.Identity, unique: true);
                legacyCollection.Insert(new Account
                {
                    Id = 1,
                    IsActive = true,
                    Identity = "legacy",
                    ImageUrl = "image",
                    Profile = new Profile { ImageUrl = "nested" }
                });
            }

            using var db = new LiteDatabase(file.Filename, new BsonMapper().UseCamelCase());
            var collection = db.GetCollection<Account>("accounts");

            Assert.Equal(0, collection.Count(x => x.ImageUrl == "image"));
            Assert.Throws<InvalidOperationException>(() => db.MigrateLegacyFieldNames<Account>("accounts"));
            Assert.True(db.GetCollection("accounts").FindById(1).ContainsKey("\u0131dentity"));

            Assert.Equal(1, db.MigrateLegacyFieldNames<Account>("accounts", (migrated, _) =>
                migrated.EnsureIndex("identity", x => x.Identity, unique: true)));

            Assert.Equal(1, collection.Count(x => x.ImageUrl == "image"));
            Assert.Equal("nested", collection.FindById(1).Profile.ImageUrl);
            Assert.Equal(0, collection.DeleteMany(x => x.ImageUrl == null));
            Assert.Throws<LiteException>(() => collection.Insert(new Account
            {
                Id = 2,
                Identity = "legacy"
            }));

            var indexes = db.GetCollection("$indexes").FindAll()
                .Where(x => x["collection"].AsString == "accounts").ToArray();
            Assert.Contains(indexes, x => x["name"].AsString == "identity" &&
                x["expression"].AsString == "$.identity" && x["unique"].AsBoolean);
        }

        [Fact]
        public void LegacyFieldNameMigration_ShouldRollbackWhenRecreatedUniqueIndexCannotBeBuilt()
        {
            using var file = new TempFile();
            using (var legacyDb = new LiteDatabase(file.Filename, new BsonMapper().UseLegacyTurkishCamelCase()))
            {
                var legacyCollection = legacyDb.GetCollection<Account>("accounts");
                legacyCollection.EnsureIndex("identity", "$.\u0131dentity");
                legacyCollection.Insert(new Account { Id = 1, Identity = "duplicate" });
                legacyCollection.Insert(new Account { Id = 2, Identity = "duplicate" });
            }

            using var db = new LiteDatabase(file.Filename, new BsonMapper().UseCamelCase());

            Assert.Throws<LiteException>(() => db.MigrateLegacyFieldNames<Account>("accounts", (migrated, _) =>
                migrated.EnsureIndex("identity", x => x.Identity, unique: true)));

            var documents = db.GetCollection("accounts").FindAll().ToArray();
            Assert.Equal(2, documents.Length);
            Assert.All(documents, document =>
            {
                Assert.True(document.ContainsKey("\u0131dentity"));
                Assert.False(document.ContainsKey("identity"));
            });
            var index = Assert.Single(db.GetCollection("$indexes").FindAll(), x =>
                x["collection"].AsString == "accounts" && x["name"].AsString == "identity");
            Assert.Equal("$.\u0131dentity", index["expression"].AsString);
            Assert.False(index["unique"].AsBoolean);
        }

        [Fact]
        public void LegacyFieldNameMigration_ShouldNotOverwriteWhenBothNamesExist()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename, new BsonMapper().UseCamelCase());
            var raw = db.GetCollection("accounts");
            raw.Insert(new BsonDocument
            {
                ["_id"] = 1,
                ["\u0131dentity"] = "legacy",
                ["identity"] = "current"
            });

            Assert.Throws<InvalidOperationException>(() => db.MigrateLegacyFieldNames<Account>("accounts"));

            var unchanged = raw.FindById(1);
            Assert.Equal("legacy", unchanged["\u0131dentity"].AsString);
            Assert.Equal("current", unchanged["identity"].AsString);
        }

        [Fact]
        public void LegacyFieldNameMigration_ShouldVisitDictionaryValuesAndTypedObjectValues()
        {
            using var file = new TempFile();
            using (var legacyDb = new LiteDatabase(file.Filename, new BsonMapper().UseLegacyTurkishCamelCase()))
            {
                legacyDb.GetCollection<DynamicAccount>("dynamic").Insert(new DynamicAccount
                {
                    Id = 1,
                    Profiles = new Dictionary<string, Profile>
                    {
                        ["primary"] = new Profile { ImageUrl = "dictionary" }
                    },
                    Payload = new Profile { ImageUrl = "object" }
                });
            }

            using var db = new LiteDatabase(file.Filename, new BsonMapper().UseCamelCase());

            Assert.Equal(1, db.MigrateLegacyFieldNames<DynamicAccount>("dynamic"));

            var result = db.GetCollection<DynamicAccount>("dynamic").FindById(1);
            Assert.Equal("dictionary", result.Profiles["primary"].ImageUrl);
            Assert.Equal("object", Assert.IsType<Profile>(result.Payload).ImageUrl);
        }

        public class Account
        {
            public int Id { get; set; }

            public bool IsActive { get; set; }

            public string UserId { get; set; }

            public string Identity { get; set; }

            public string ImageUrl { get; set; }

            public Profile Profile { get; set; }
        }

        public class DynamicAccount
        {
            public int Id { get; set; }

            public Dictionary<string, Profile> Profiles { get; set; }

            public object Payload { get; set; }
        }

        public class Profile
        {
            public string ImageUrl { get; set; }
        }

        private static CultureInfo TurkishCulture
        {
            get
            {
                try
                {
                    return CultureInfo.GetCultureInfo("tr-TR");
                }
                catch (CultureNotFoundException)
                {
                    return null;
                }
            }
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

        public class AliasLookupAccount
        {
            public int Id { get; set; }

            public string First { get; set; }

            public string Second { get; set; }
        }
    }
}
