using System;

namespace LiteDB
{
    public partial class BsonMapper
    {
        private const string SerializeAction = MappingFailure.Serializing;
        private const string DeserializeAction = "deserializing";

        // Up to this depth a user callback that keeps the exception never sees it change.
        private const int CopiedMembers = 32;

        /// <summary>
        /// Describe a member failure as one sentence: the member path from the outermost entity, then the original error.
        /// A failure that already carries a path (it happened in a nested entity) is extended, not wrapped again, so the
        /// original exception stays the direct InnerException however deep the member sits. Throw the result after the
        /// catch block, not in it: the stack that throwing the original exception took is only free again by then.
        /// </summary>
        private static LiteException MemberFailure(string action, Type entity, MemberMapper member, Exception error, BsonValue stored = null) =>
            MemberFailure(action, entity.Name + "." + member.MemberName, error, stored);

        internal static LiteException DeserializeMemberFailure(string segment, Exception error, BsonValue stored) =>
            MemberFailure(DeserializeAction, segment, error, stored);

        private static LiteException MemberFailure(string action, string segment, Exception error, BsonValue stored)
        {
            var nested = (error as LiteException)?.Mapping;
            var extends = nested != null && nested.Action == action;
            var cause = extends ? error.InnerException : error;
            var mapping = extends ? new MappingFailure(nested) : new MappingFailure(action, stored?.Type.ToString());
            mapping.AddOuter(segment);

            return new LiteException((cause as LiteException)?.ErrorCode ?? LiteException.MAPPING_ERROR, cause, mapping);
        }

        /// <summary>
        /// Exception filter: below many entities, or where the stack runs low, add the member to the exception itself and
        /// let it pass. Catching it and throwing an extended copy in every entity holds the stack of each throw until the
        /// last one, which ended the process below about 150 nested entities, and takes quadratic time. The filter runs on
        /// top of the whole failed call, so it only notes the member. A refusal for lack of stack passes as it is.
        /// </summary>
        private static bool ExtendMemberFailure(string action, Type entity, MemberMapper member, Exception error)
        {
            if (!(error is LiteException lite)) return false;
            if (lite.StackExhausted) return true;
            if (lite.Mapping == null) return false;

            var extends = lite.Mapping.Action == action;
            if ((!extends || lite.Mapping.Depth < CopiedMembers) && NestingGuard.HasStack()) return false;

            // a callback switched between reading and writing, which starts a new path while there is stack for it
            if (extends) lite.Mapping.AddOuter(entity.Name + "." + member.MemberName);
            return true;
        }

        /// <summary>
        /// A stored value of the wrong type passes through Deserialize unchanged and only fails in the compiled setter.
        /// Other exceptions belong to the user's setter and are left alone.
        /// </summary>
        private void SetMember(Type entity, MemberMapper member, object instance, object value, BsonValue stored)
        {
            Exception failure;
            try
            {
                member.Setter(instance, value);
                return;
            }
            catch (InvalidCastException error)
            {
                failure = error;
            }
            throw MemberFailure(DeserializeAction, entity, member, failure, stored);
        }
    }
}
