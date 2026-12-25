#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB
{
    /// <summary>
    /// Which member of a class is stored as "_id". The library and the source generator compile this same file, so that
    /// runtime mapping and generated mapping choose the same member.
    /// </summary>
    internal static class IdMemberRule
    {
        /// <summary>Select the ID, or null if the class has none. Of several candidates the first one counts.</summary>
        /// <param name="members">
        /// The members in the order of reflection: those of the class before those of its bases. Ignored members belong
        /// to them: a class whose ID is ignored has no ID.
        /// </param>
        /// <param name="getName">The name of a member.</param>
        /// <param name="getMappedType">The name of the class that is mapped.</param>
        /// <param name="getDeclaringType">The name of the class that declares a member.</param>
        /// <param name="isMarked">Whether an attribute makes a member the ID, the most important attribute first.</param>
        public static T? Select<T>(
            IEnumerable<T> members,
            Func<T, string> getName,
            Func<T, string> getMappedType,
            Func<T, string> getDeclaringType,
            params Func<T, bool>[] isMarked) where T : class
        {
            return isMarked.Select(isId => members.FirstOrDefault(isId)).FirstOrDefault(member => member != null) ??
                Find(_ => "Id") ??
                Find(member => getMappedType(member) + "Id") ??
                Find(member => getDeclaringType(member) + "Id");

            T? Find(Func<T, string> getIdName) =>
                members.FirstOrDefault(member => getName(member).Equals(getIdName(member), StringComparison.OrdinalIgnoreCase));
        }
    }
}
