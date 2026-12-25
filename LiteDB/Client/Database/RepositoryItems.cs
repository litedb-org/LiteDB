using System.Collections.Generic;
using System.ComponentModel;

namespace LiteDB
{
    /// <summary>
    /// The compiler creates this list for a collection expression passed to a repository, such as
    /// <c>repo.Insert&lt;Item&gt;([a, b])</c>. Do not use it in your own code: pass an array or a list.
    /// </summary>
    /// <remarks>
    /// A collection expression fits the T[] and the List&lt;T&gt; overload equally well, which is a compile
    /// error (CS0121). A type that converts to both is the better match in every C# version that has collection
    /// expressions; OverloadResolutionPriority would need C# 13, and applications for .NET 8 default to C# 12.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class RepositoryItems<T> : List<T>
    {
        /// <summary>Copy the items to an array.</summary>
        public static implicit operator T[](RepositoryItems<T> items)
        {
            Utils.Reachability.Sometimes("api:RepositoryItems.T");
            return items?.ToArray();
        }
    }
}
