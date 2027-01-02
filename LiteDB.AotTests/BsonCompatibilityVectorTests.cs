using System;

using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests
{
    [TestClass]
    public sealed class BsonCompatibilityVectorTests
    {
        [TestMethod]
        public void ScalarRecord_MatchesGoldenAndCrossReadsWithoutGenericConversion()
        {
            var golden = new BsonDocument
            {
                ["_id"] = 1,
                [nameof(GeneratedScalarRecord.Score)] = 42
            };
            var vector = new BsonCompatibilityVector<GeneratedScalarRecord, GeneratedScalarRecord>
            {
                CreateOrdinary = CreateEntity,
                CreateGenerated = CreateEntity,
                CreateOrdinaryMapper = CreateOrdinaryMapper,
                CreateGeneratedMapper = CreateGuardedGeneratedMapper,
                Golden = golden,
                VerifyOrdinary = VerifyEntity,
                VerifyGenerated = VerifyEntity
            };

            vector.Execute();

            Assert.AreEqual(BsonCompatibilityAssert.Fingerprint(golden),
                BsonCompatibilityAssert.Fingerprint(new BsonDocument
                {
                    [nameof(GeneratedScalarRecord.Score)] = 42,
                    ["_id"] = 1
                }));
        }

        [TestMethod]
        public void SingleLevelInheritedRecord_MatchesGoldenAndCrossReadsWithoutGenericConversion()
        {
            var vector = new BsonCompatibilityVector<SingleLevelExecutionRecord, SingleLevelExecutionRecord>
            {
                CreateOrdinary = static () => new SingleLevelExecutionRecord { Id = 17, BaseValue = 3, DerivedValue = "derived" },
                CreateGenerated = static () => new SingleLevelExecutionRecord { Id = 17, BaseValue = 3, DerivedValue = "derived" },
                CreateOrdinaryMapper = CreateOrdinaryMapper,
                CreateGeneratedMapper = CreateGuardedGeneratedMapper,
                Golden = new BsonDocument { ["_id"] = 17, ["BaseValue"] = 3, ["DerivedValue"] = "derived" },
                VerifyOrdinary = VerifySingleLevel,
                VerifyGenerated = VerifySingleLevel
            };

            vector.Execute();
        }

        [TestMethod]
        public void MultiLevelOverrideRecord_PreservesResolvedAttributesIgnoresAndProjection()
        {
            var vector = new BsonCompatibilityVector<HierarchyExecutionRecord, HierarchyExecutionRecord>
            {
                CreateOrdinary = CreateHierarchy,
                CreateGenerated = CreateHierarchy,
                CreateOrdinaryMapper = CreateOrdinaryMapper,
                CreateGeneratedMapper = CreateGuardedGeneratedMapper,
                Golden = new BsonDocument { ["_id"] = 23, ["middle_name"] = "resolved", ["DerivedScore"] = 9 },
                VerifyOrdinary = VerifyHierarchy,
                VerifyGenerated = VerifyHierarchy
            };

            vector.Execute();
        }

        [TestMethod]
        public void WideRecord_MatchesGoldenInBothStorageFormats()
        {
            static ScalarCompatibilityRecord Create() => new()
            {
                Id = 31, BooleanValue = true, ByteValue = 255, SignedByteValue = -128, Character = 'é', SignedShort = short.MinValue,
                UnsignedShort = ushort.MaxValue, SignedInteger = int.MinValue, UnsignedInteger = uint.MaxValue, SignedLong = long.MinValue,
                UnsignedLong = ulong.MaxValue, SingleValue = 1.5f, DoubleValue = -0.0, DecimalValue = -12.340m, State = GeneratedScalarState.Completed,
                Timestamp = new DateTime(2026, 3, 1, 12, 30, 15, 123, DateTimeKind.Utc), ObjectId = new ObjectId("0102030405060708090a0b0c"),
                CorrelationId = new Guid("00112233-4455-6677-8899-aabbccddeeff"), Payload = [0, 127, 255], Name = "wide 世界",
                NullableInteger = 5, NullableState = GeneratedScalarState.Ready
            };
            static void Verify(ScalarCompatibilityRecord entity, BsonValue id)
            {
                Assert.AreEqual(31, id.AsInt32);
                Assert.AreEqual(GeneratedReadParityTests.Describe(Create()), GeneratedReadParityTests.Describe(entity));
            }
            var vector = new BsonCompatibilityVector<ScalarCompatibilityRecord, ScalarCompatibilityRecord>
            {
                CreateOrdinary = Create,
                CreateGenerated = Create,
                CreateOrdinaryMapper = CreateOrdinaryMapper,
                CreateGeneratedMapper = CreateGuardedGeneratedMapper,
                IsStoredCompactly = true,
                Golden = new BsonDocument
                {
                    ["_id"] = 31, ["BooleanValue"] = true, ["ByteValue"] = 255, ["SignedByteValue"] = -128, ["Character"] = "é",
                    ["SignedShort"] = (int)short.MinValue, ["UnsignedShort"] = (int)ushort.MaxValue, ["SignedInteger"] = int.MinValue,
                    ["UnsignedInteger"] = (long)uint.MaxValue, ["SignedLong"] = long.MinValue, ["UnsignedLong"] = -1L, ["SingleValue"] = 1.5,
                    ["DoubleValue"] = -0.0, ["DecimalValue"] = -12.340m, ["State"] = "Completed",
                    ["Timestamp"] = new DateTime(2026, 3, 1, 12, 30, 15, 123, DateTimeKind.Utc).ToLocalTime(),
                    ["ObjectId"] = new ObjectId("0102030405060708090a0b0c"), ["CorrelationId"] = new Guid("00112233-4455-6677-8899-aabbccddeeff"),
                    ["Payload"] = new byte[] { 0, 127, 255 }, ["Name"] = "wide 世界", ["NullableInteger"] = 5, ["NullableState"] = "Ready"
                },
                VerifyOrdinary = Verify,
                VerifyGenerated = Verify
            };

            vector.Execute();
        }

        [TestMethod]
        public void TypedComparison_RejectsTypeFieldNullArrayAndNestedShapeChanges()
        {
            var expected = new BsonDocument
            {
                ["number"] = 1,
                ["nullable"] = BsonValue.Null,
                ["items"] = new BsonArray { "a", "b" },
                ["nested"] = new BsonDocument { ["payload"] = new byte[] { 0, 127, 255 } }
            };

            Assert.ThrowsException<AssertFailedException>(() => BsonCompatibilityAssert.AreEqual(expected,
                new BsonDocument { ["number"] = 1L, ["nullable"] = BsonValue.Null, ["items"] = new BsonArray { "a", "b" }, ["nested"] = new BsonDocument { ["payload"] = new byte[] { 0, 127, 255 } } }));
            Assert.ThrowsException<AssertFailedException>(() => BsonCompatibilityAssert.AreEqual(expected,
                new BsonDocument { ["renamed"] = 1, ["nullable"] = BsonValue.Null, ["items"] = new BsonArray { "a", "b" }, ["nested"] = new BsonDocument { ["payload"] = new byte[] { 0, 127, 255 } } }));
            Assert.ThrowsException<AssertFailedException>(() => BsonCompatibilityAssert.AreEqual(expected,
                new BsonDocument { ["number"] = 1, ["items"] = new BsonArray { "a", "b" }, ["nested"] = new BsonDocument { ["payload"] = new byte[] { 0, 127, 255 } } }));
            Assert.ThrowsException<AssertFailedException>(() => BsonCompatibilityAssert.AreEqual(expected,
                new BsonDocument { ["number"] = 1, ["nullable"] = BsonValue.Null, ["items"] = new BsonArray { "b", "a" }, ["nested"] = new BsonDocument { ["payload"] = new byte[] { 0, 127, 255 } } }));
            Assert.ThrowsException<AssertFailedException>(() => BsonCompatibilityAssert.AreEqual(expected,
                new BsonDocument { ["number"] = 1, ["nullable"] = BsonValue.Null, ["items"] = new BsonArray { "a", "b" }, ["nested"] = new BsonDocument { ["different"] = new byte[] { 0, 127, 255 } } }));
        }

        private static GeneratedScalarRecord CreateEntity() => new()
        {
            Score = 42
        };

        private static BsonMapper CreateOrdinaryMapper() => new();

        private static HierarchyExecutionRecord CreateHierarchy() => new()
        {
            EntityKey = 23,
            DisplayName = "resolved",
            DerivedScore = 9
        };

        private static BsonMapper CreateGuardedGeneratedMapper()
        {
            var mapper = new ThrowingConversionMapper();
            LiteDbGeneratedMappings.Register(mapper);
            return mapper;
        }

        private static void VerifyEntity(GeneratedScalarRecord entity, BsonValue id)
        {
            Assert.AreEqual(1, id.AsInt32);
            Assert.AreEqual(1, entity.Id);
            Assert.AreEqual(42, entity.Score);
            Assert.IsNull(entity.Name);
        }

        private static void VerifySingleLevel(SingleLevelExecutionRecord entity, BsonValue id)
        {
            Assert.AreEqual(17, id.AsInt32);
            Assert.AreEqual(17, entity.Id);
            Assert.AreEqual(3, entity.BaseValue);
            Assert.AreEqual("derived", entity.DerivedValue);
        }

        private static void VerifyHierarchy(HierarchyExecutionRecord entity, BsonValue id)
        {
            Assert.AreEqual(23, id.AsInt32);
            Assert.AreEqual(23, entity.EntityKey);
            Assert.AreEqual("resolved", entity.DisplayName);
            Assert.AreEqual(9, entity.DerivedScore);
            Assert.AreEqual("resolved:9", entity.Projection);
            Assert.IsNull(entity.IgnoredValue);
            Assert.AreEqual(1, entity.IdSetterCalls);
        }
    }
}
