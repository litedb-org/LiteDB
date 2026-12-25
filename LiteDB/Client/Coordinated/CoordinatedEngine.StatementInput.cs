#if NET8_0_OR_GREATER
using System.Collections;
using System.Collections.Generic;
using LiteDB.Client.Coordinated;

namespace LiteDB.Engine
{
    public sealed partial class CoordinatedEngine
    {
        /// <summary>The caller's documents of a statement that a client sends: calls they make belong to that statement.</summary>
        private sealed class StatementInput : IEnumerable<BsonDocument>
        {
            private readonly CoordinatedEngine _engine;
            private readonly CoordinatorClient _client;
            private readonly IEnumerable<BsonDocument> _documents;

            internal StatementInput(CoordinatedEngine engine, CoordinatorClient client, IEnumerable<BsonDocument> documents)
            {
                _engine = engine;
                _client = client;
                _documents = documents;
            }

            public IEnumerator<BsonDocument> GetEnumerator() => new Enumerator(this, _documents.GetEnumerator());

            IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

            private sealed class Enumerator : IEnumerator<BsonDocument>, IStatementDocuments
            {
                private readonly StatementInput _input;
                private readonly IEnumerator<BsonDocument> _documents;
                private bool _refuse;

                internal Enumerator(StatementInput input, IEnumerator<BsonDocument> documents)
                {
                    _input = input;
                    _documents = documents;
                }

                public BsonDocument Current => _documents.Current;

                object IEnumerator.Current => this.Current;

                public bool MoveNext()
                {
                    var outer = _input._engine._statement.Value;
                    _input._engine._statement.Value = _input._client;
                    try { return _documents.MoveNext(); }
                    finally { _input._engine._statement.Value = outer; }
                }

                public void Reset() => _documents.Reset();

                /// <summary>The statement failed. What the end of its documents would write can no longer be a part of it.</summary>
                public void Refuse() => _refuse = true;

                public void Dispose()
                {
                    var outer = _input._engine._statement.Value;
                    if (_refuse) _input._engine._statement.Value = _input._client;
                    try { _documents.Dispose(); }
                    finally { _input._engine._statement.Value = outer; }
                }
            }
        }
    }
}
#endif
