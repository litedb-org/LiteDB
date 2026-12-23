#if NET8_0_OR_GREATER
using System.Collections.Generic;
using System.ComponentModel;

namespace LiteDB
{
    // Default members, so an implementation written for 5.0.21 needs none of them. netstandard2.0 has no
    // default members, and an extension method cannot win over the applicable Insert<T>(T): there these
    // overloads exist on LiteRepository only, and an ILiteRepository call is the one 5.0.21 made.
    public partial interface ILiteRepository
    {
        /// <summary>Insert the documents in an array and return the inserted count.</summary>
        int Insert<T>(T[] entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Insert");
            return this.Insert<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Insert the documents in a list and return the inserted count.</summary>
        int Insert<T>(List<T> entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Insert");
            return this.Insert<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Insert the documents of a collection expression and return the inserted count.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        int Insert<T>(RepositoryItems<T> entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Insert");
            return this.Insert<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Update the documents in an array and return the updated count.</summary>
        int Update<T>(T[] entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Update");
            return this.Update<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Update the documents in a list and return the updated count.</summary>
        int Update<T>(List<T> entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Update");
            return this.Update<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Update the documents of a collection expression and return the updated count.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        int Update<T>(RepositoryItems<T> entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Update");
            return this.Update<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Upsert the documents in an array and return the inserted count.</summary>
        int Upsert<T>(T[] entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Upsert");
            return this.Upsert<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Upsert the documents in a list and return the inserted count.</summary>
        int Upsert<T>(List<T> entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Upsert");
            return this.Upsert<T>((IEnumerable<T>)entities, collectionName);
        }

        /// <summary>Upsert the documents of a collection expression and return the inserted count.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        int Upsert<T>(RepositoryItems<T> entities, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:ILiteRepository.Upsert");
            return this.Upsert<T>((IEnumerable<T>)entities, collectionName);
        }
    }
}
#endif
