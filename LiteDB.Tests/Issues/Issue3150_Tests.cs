using System.Globalization;
using System.IO;
using Xunit;

namespace LiteDB.Tests.Issues
{
    public class Issue3150_Tests
    {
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
    }
}
