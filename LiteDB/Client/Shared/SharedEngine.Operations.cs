using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;
using LiteDB.Vector;

namespace LiteDB
{
    public partial class SharedEngine
    {
        #region Read Operation
        public BsonValue Pragma(string name)
        {
            return QueryDatabase(() => _engine.Pragma(name));
        }

        public bool Pragma(string name, BsonValue value)
        {
            return WriteDatabase(() => _engine.Pragma(name, value), scoped: true);
        }

        #endregion

        #region Write Operations

        public int Checkpoint() => WriteDatabase(() => _engine.Checkpoint(), scoped: true);

        public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        {
            return WriteDatabase(() => _engine.Insert(collection, docs, autoId), scoped: docs is BsonDocument[]);
        }

        public int Update(string collection, IEnumerable<BsonDocument> docs)
        {
            return WriteDatabase(() => _engine.Update(collection, docs), scoped: docs is BsonDocument[]);
        }

        public int UpdateMany(string collection, BsonExpression extend, BsonExpression predicate)
        {
            return WriteDatabase(() => _engine.UpdateMany(collection, extend, predicate), scoped: true);
        }

        public int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        {
            return WriteDatabase(() => _engine.Upsert(collection, docs, autoId), scoped: docs is BsonDocument[]);
        }

        public int Delete(string collection, IEnumerable<BsonValue> ids)
        {
            return WriteDatabase(() => _engine.Delete(collection, ids), scoped: ids is BsonValue[]);
        }

        public int DeleteMany(string collection, BsonExpression predicate)
        {
            return WriteDatabase(() => _engine.DeleteMany(collection, predicate), scoped: true);
        }

        public bool DropCollection(string name)
        {
            return WriteDatabase(() => _engine.DropCollection(name), scoped: true);
        }

        public bool RenameCollection(string name, string newName)
        {
            return WriteDatabase(() => _engine.RenameCollection(name, newName), scoped: true);
        }

        public bool DropIndex(string collection, string name)
        {
            return WriteDatabase(() => _engine.DropIndex(collection, name), scoped: true);
        }

        public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique)
        {
            return WriteDatabase(() => _engine.EnsureIndex(collection, name, expression, unique), scoped: true);
        }

        public bool EnsureVectorIndex(string collection, string name, BsonExpression expression, VectorIndexOptions options)
        {
            return WriteDatabase(() => _engine.EnsureVectorIndex(collection, name, expression, options), scoped: true);
        }

        #endregion
    }
}
