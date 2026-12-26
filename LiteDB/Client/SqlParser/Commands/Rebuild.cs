using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Engine;
using static LiteDB.Constants;

namespace LiteDB
{
    internal partial class SqlParser
    {
        /// <summary>
        /// SHRINK
        /// </summary>
        private BsonDataReader ParseRebuild()
        {
            _tokenizer.ReadToken().Expect("REBUILD");

            var options = new RebuildOptions();

            // read <eol> or ;
            var next = _tokenizer.LookAhead();

            if (next.Type == TokenType.EOF || next.Type == TokenType.SemiColon)
            {
                options = null;

                _tokenizer.ReadToken();
            }
            else
            {
                var reader = new JsonReader(_tokenizer);
                var json = reader.Deserialize();

                if (json.IsDocument == false) throw LiteException.UnexpectedToken(next);

                // Options in a second document were dropped without a word.
                _tokenizer.ReadToken().Expect(TokenType.EOF, TokenType.SemiColon);

                // An unknown name and a value of another type were ignored, and the statement reported success
                // without the change.
                foreach (var name in json.AsDocument.Keys)
                {
                    if (!_rebuildOptions.Contains(name, StringComparer.OrdinalIgnoreCase))
                        throw new ArgumentException($"REBUILD has no option '{name}'. Nothing was changed.");
                }
                Require(json, "password", BsonType.String);
                Require(json, "removePassword", BsonType.Boolean);
                Require(json, "collation", BsonType.String);

                if (json["password"].IsString)
                {
                    options.Password = json["password"];
                }

                if (json["removePassword"].IsBoolean)
                {
                    options.RemovePassword = json["removePassword"];
                }

                if (json["collation"].IsString)
                {
                    options.Collation = new Collation(json["collation"].AsString);
                }
            }

            var diff = _engine.Rebuild(options);

            return new BsonDataReader((int)diff);
        }

        private static readonly string[] _rebuildOptions = { "password", "removePassword", "collation" };

        private static void Require(BsonValue options, string name, BsonType type)
        {
            var value = options[name];

            if (!value.IsNull && value.Type != type)
                throw new ArgumentException($"REBUILD option '{name}' must be a {type} value, not {value.Type}. Nothing was changed.");
        }
    }
}