using System;

namespace LiteDB
{
    public partial class BsonMapper
    {
        private static LiteException MissingConstructorParameterNames(Type type) =>
            new LiteException(LiteException.INVALID_CTOR,
                "Constructor parameter names are missing for '{0}'. Preserve constructor metadata when trimming or register a constructor with Entity<T>().Ctor(...).",
                type.FullName);

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        private void SerializeMember(BsonDocument document, MemberMapper member, object instance, int depth)
        {
            Exception failure;
            try
            {
                var value = member.Getter(instance);
                if (value == null && !this.SerializeNullValues && member.FieldName != "_id") return;
                document[member.FieldName] = member.Serialize != null
                    ? member.Serialize(value, this)
                    : this.Serialize(member.DataType, value, depth);
                return;
            }
            catch (Exception error) when (!ExtendMemberFailure(SerializeAction, instance.GetType(), member, error))
            {
                failure = error;
            }
            throw MemberFailure(SerializeAction, instance.GetType(), member, failure);
        }
    }
}
