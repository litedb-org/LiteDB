using System;
using System.Collections.Generic;
using LiteDB.Engine;

namespace LiteDB.Tests.Mapper
{
    public enum ReadState { Idle, Busy, Done }

    /// <summary>
    /// An entity with every kind of member the source generator supports. Its map has the form the generator emits;
    /// LiteDB.AotTests compares the emitted one. Setters report to <see cref="OnSet"/> before they assign.
    /// </summary>
    public sealed class ReadRecord
    {
        [ThreadStatic] internal static Action<ReadRecord, string> OnSet;

        private string _name;
        private long _score;

        public int Id { get; set; }
        public string Name { get => _name; set { OnSet?.Invoke(this, nameof(Name)); _name = value; } }
        public long Score { get => _score; set { OnSet?.Invoke(this, nameof(Score)); _score = value; } }
        public double Ratio { get; set; }
        public decimal Amount { get; set; }
        public bool Flag { get; set; }
        public DateTime When { get; set; }
        public Guid Key { get; set; }
        public ObjectId Oid { get; set; }
        public byte[] Blob { get; set; }
        public ReadState State { get; set; }
        public int? Optional { get; set; }
        public List<string> Tags { get; set; }
        public string[] Codes { get; set; }
        public BsonValue Any { get; set; }

        internal static readonly string[] Fields =
        {
            "_id", "Name", "Score", "Ratio", "Amount", "Flag", "When", "Key", "Oid", "Blob", "State", "Optional", "Tags", "Codes", "Any"
        };

        internal static ReadRecord Create(int id) => new ReadRecord
        {
            Id = id,
            Name = "name " + id % 7,
            Score = id % 10,
            Ratio = id / 3.0,
            Amount = id * 1.25m,
            Flag = id % 2 == 0,
            When = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(id),
            Key = new Guid(id, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            Oid = new ObjectId(id, 2, 3, 4),
            Blob = new[] { (byte)id, (byte)0, (byte)255 },
            State = (ReadState)(id % 3),
            Optional = id % 4 == 0 ? (int?)null : id,
            Tags = new List<string> { "tag " + id, null, "" },
            Codes = new[] { "code " + id % 5 },
            Any = new BsonDocument { ["Inner"] = id, ["Items"] = new BsonArray { 1, "two" } }
        };

        internal static BsonDocument Serialize(ReadRecord entity, GeneratedExecutionOptions options)
        {
            BsonArray Strings(IEnumerable<string> values)
            {
                var array = new BsonArray();
                foreach (var value in values) array.Add(value);
                return array;
            }

            var document = new BsonDocument { ["_id"] = entity.Id };
            if (entity.Name != null) document["Name"] = entity.Name;
            document["Score"] = entity.Score;
            document["Ratio"] = entity.Ratio;
            document["Amount"] = entity.Amount;
            document["Flag"] = entity.Flag;
            document["When"] = entity.When;
            document["Key"] = entity.Key;
            if (entity.Oid != null) document["Oid"] = entity.Oid;
            if (entity.Blob != null) document["Blob"] = entity.Blob;
            document["State"] = options.EnumAsInteger ? new BsonValue((int)entity.State) : new BsonValue(entity.State.ToString());
            if (entity.Optional != null || options.SerializeNullValues) document["Optional"] = entity.Optional == null ? BsonValue.Null : new BsonValue(entity.Optional.Value);
            if (entity.Tags != null) document["Tags"] = Strings(entity.Tags);
            if (entity.Codes != null) document["Codes"] = Strings(entity.Codes);
            if (entity.Any != null) document["Any"] = entity.Any;
            return document;
        }

        internal static ReadRecord Deserialize(BsonDocument document, GeneratedExecutionOptions options)
        {
            var entity = new ReadRecord();
            if (document.TryGetValue("_id", out var value) && !value.IsNull) entity.Id = value.AsInt32;
            if (document.TryGetValue("Name", out value) && !value.IsNull) entity.Name = value.AsString;
            else if (document.TryGetValue("Name", out value) && value.IsNull) entity.Name = null;
            if (document.TryGetValue("Score", out value) && !value.IsNull) entity.Score = value.AsInt64;
            if (document.TryGetValue("Ratio", out value) && !value.IsNull) entity.Ratio = value.AsDouble;
            if (document.TryGetValue("Amount", out value) && !value.IsNull) entity.Amount = value.AsDecimal;
            if (document.TryGetValue("Flag", out value) && !value.IsNull) entity.Flag = value.AsBoolean;
            if (document.TryGetValue("When", out value) && !value.IsNull) entity.When = value.AsDateTime;
            if (document.TryGetValue("Key", out value) && !value.IsNull) entity.Key = value.AsGuid;
            if (document.TryGetValue("Oid", out value) && !value.IsNull) entity.Oid = value.AsObjectId;
            if (document.TryGetValue("Blob", out value) && !value.IsNull) entity.Blob = (byte[])value.RawValue;
            if (document.TryGetValue("State", out value) && !value.IsNull)
                entity.State = value.IsString ? (ReadState)Enum.Parse(typeof(ReadState), value.AsString) : (ReadState)value.AsInt32;
            if (document.TryGetValue("Optional", out value) && !value.IsNull) entity.Optional = value.AsInt32;
            else if (document.TryGetValue("Optional", out value) && value.IsNull) entity.Optional = null;
            if (document.TryGetValue("Tags", out value) && !value.IsNull)
            {
                var list = new List<string>(value.AsArray.Count);
                foreach (var item in value.AsArray) list.Add(item.IsNull ? null : item.AsString);
                entity.Tags = list;
            }
            if (document.TryGetValue("Codes", out value) && !value.IsNull)
            {
                var array = value.AsArray;
                var codes = new string[array.Count];
                for (var i = 0; i < codes.Length; i++) codes[i] = array[i].IsNull ? null : array[i].AsString;
                entity.Codes = codes;
            }
            if (document.TryGetValue("Any", out value)) entity.Any = value;
            return entity;
        }

        internal static ReadRecord Read(GeneratedDocumentReader reader, GeneratedExecutionOptions options)
        {
            var entity = new ReadRecord();
            if (reader.HasValue(0)) entity.Id = reader.ReadInt32(0);
            if (reader.HasValue(1)) entity.Name = reader.ReadString(1);
            else if (reader.IsNull(1)) entity.Name = null;
            if (reader.HasValue(2)) entity.Score = reader.ReadInt64(2);
            if (reader.HasValue(3)) entity.Ratio = reader.ReadDouble(3);
            if (reader.HasValue(4)) entity.Amount = reader.ReadDecimal(4);
            if (reader.HasValue(5)) entity.Flag = reader.ReadBoolean(5);
            if (reader.HasValue(6)) entity.When = reader.ReadDateTime(6);
            if (reader.HasValue(7)) entity.Key = reader.ReadGuid(7);
            if (reader.HasValue(8)) entity.Oid = reader.ReadObjectId(8);
            if (reader.HasValue(9)) entity.Blob = reader.ReadBinary(9);
            if (reader.HasValue(10))
                entity.State = reader.IsString(10) ? (ReadState)Enum.Parse(typeof(ReadState), reader.ReadString(10)) : (ReadState)reader.ReadInt32(10);
            if (reader.HasValue(11)) entity.Optional = reader.ReadInt32(11);
            else if (reader.IsNull(11)) entity.Optional = null;
            if (reader.HasValue(12)) entity.Tags = reader.ReadStringList(12);
            if (reader.HasValue(13)) entity.Codes = reader.ReadStringArray(13);
            if (reader.HasValue(14) || reader.IsNull(14)) entity.Any = reader.ReadValue(14);
            return entity;
        }

        /// <summary>A mapper whose map reads stored values directly, or only documents as maps did before.</summary>
        internal static BsonMapper Mapper(bool direct, Func<GeneratedDocumentReader, GeneratedExecutionOptions, ReadRecord> read = null)
        {
            var entity = new EntityMapper(typeof(ReadRecord));
            foreach (var property in typeof(ReadRecord).GetProperties())
            {
                entity.Members.Add(new MemberMapper
                {
                    FieldName = property.Name == nameof(Id) ? "_id" : property.Name, MemberName = property.Name,
                    DataType = property.PropertyType, UnderlyingType = property.PropertyType
                });
            }
            entity.Members[0].AutoId = true;
            entity.Members[0].Setter = (record, id) => ((ReadRecord)record).Id = (int)id;

            var mapper = new BsonMapper();
            mapper.RegisterGeneratedEntityMapper(entity);
            mapper.RegisterGeneratedExecutionMap(direct
                ? new GeneratedEntityMap<ReadRecord>(Serialize, Deserialize, Fields, read ?? Read)
                : new GeneratedEntityMap<ReadRecord>(Serialize, Deserialize));
            return mapper;
        }

        /// <summary>Everything the entity holds, with types, for comparisons.</summary>
        internal string Describe() => string.Join("|", Id, Name ?? "null", Score, BitConverter.DoubleToInt64Bits(Ratio),
            string.Join(",", decimal.GetBits(Amount)), Flag, When.Ticks + "/" + When.Kind, Key, Oid?.ToString() ?? "null",
            Blob == null ? "null" : BitConverter.ToString(Blob), State, Optional?.ToString() ?? "null",
            Strings(Tags), Strings(Codes), Any == null ? "null" : Any.Type + JsonSerializer.Serialize(Any));

        private static string Strings(IEnumerable<string> values)
        {
            if (values == null) return "null";
            var text = "[";
            foreach (var value in values) text += (value == null ? "null" : "'" + value + "'") + ";";
            return text + "]";
        }
    }
}
