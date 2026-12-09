using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using EvoS.Framework.Misc;
using log4net;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace EvoS.Framework.DataAccess.Mongo
{
    public class MongoDao<TKey, TEntry> where TEntry: class
    {
        private static readonly ILog log = LogManager.GetLogger("MongoDao");
        
        private const MongoCollectionSettings settings = null;

        protected readonly IMongoCollection<TEntry> c;

        // The entry's id member, for Key; null if it has none, or it is not a TKey
        private readonly Expression<Func<TEntry, TKey>> _idMember;

        protected MongoDao(string collectionName, params CreateIndexModel<TEntry>[] indices)
        {
            IMongoDatabase mongo = MongoDB.GetDatabase();
            List<string> collections = mongo.ListCollectionNames().ToList();
            bool init = !collections.Contains(collectionName);
            if (init)
            {
                log.Info($"Collection {collectionName} not found in [{string.Join(", ", collections)}], creating...");
                try
                {
                    mongo.CreateCollection(collectionName); // TODO MONGO settings
                }
                catch (MongoCommandException e) when (e.CodeName == "NamespaceExists")
                {
                    // Created since it was looked for, by another instance of the DAO
                }
                catch (Exception e)
                {
                    log.Error("Failed to create a collection", e);
                    throw;
                }
            }
            c = mongo.GetCollection<TEntry>(collectionName, settings);
            _idMember = IdMember();
            // On every start, so that an index added to a DAO is created on a collection that exists already. One that
            // is there is left as it is; one that conflicts with an index there (the same keys under another name or
            // with other options, or its name taken by other keys) fails the start.
            if (!indices.IsNullOrEmpty())
            {
                try
                {
                    c.Indexes.CreateMany(indices);
                }
                catch (Exception e)
                {
                    log.Error("Failed to create an index", e);
                    throw;
                }
            }
        }

        protected void DropIndexIfExists(BsonDocument keys)
        {
            try
            {
                foreach (BsonDocument index in c.Indexes.List().ToList())
                {
                    if (SameKeys(index["key"].AsBsonDocument, keys))
                    {
                        string name = index["name"].AsString;
                        log.Info($"Dropping index {name} of {c.CollectionNamespace.CollectionName}, which is no longer used");
                        c.Indexes.DropOne(name);
                    }
                }
            }
            catch (Exception e)
            {
                log.Error($"Failed to drop the index {keys} of {c.CollectionNamespace.CollectionName}", e);
            }
        }

        private static bool SameKeys(BsonDocument a, BsonDocument b)
        {
            return a.ElementCount == b.ElementCount
                   && a.Elements.Zip(b.Elements).All(pair =>
                       pair.First.Name == pair.Second.Name
                       && (pair.First.Value.IsNumeric && pair.Second.Value.IsNumeric
                           ? pair.First.Value.ToDouble() == pair.Second.Value.ToDouble()
                           : pair.First.Value == pair.Second.Value));
        }

        protected TEntry findById(TKey id)
        {
            return c.Find(Key(id)).FirstOrDefault();
        }

        protected void insert(TKey id, TEntry entry)
        {
            c.ReplaceOne(
                filter: Key(id),
                options: new ReplaceOptions { IsUpsert = true },
                replacement: entry);
        }

        protected UpdateResult UpdateField<TField>(TKey id, TEntry entry, FieldDefinition<TField> field)
        {
            return c.UpdateOne(
                Key(id), 
                u.Set(field._expr, field._compiled.Invoke(entry)));
        }

        protected UpdateResult UpdateField<TField>(TKey id, TField entry, FieldDefinition<TField> field)
        {
            return c.UpdateOne(
                Key(id), 
                u.Set(field._expr, entry));
        }
        
        protected static FilterDefinitionBuilder<TEntry> f => Builders<TEntry>.Filter;
        protected static UpdateDefinitionBuilder<TEntry> u => Builders<TEntry>.Update;
        protected static SortDefinitionBuilder<TEntry> s => Builders<TEntry>.Sort;
        protected static ProjectionDefinitionBuilder<TEntry> p => Builders<TEntry>.Projection;

        // By the id member, so that the driver writes the key with the member's serializer, as the entry is stored. By
        // the name "_id" it writes it with its default serializer for a TKey: a member stored otherwise (one with a
        // [BsonRepresentation]) then matches nothing, and a Guid, which has no default representation, throws.
        protected FilterDefinition<TEntry> Key(TKey id)
        {
            if (_idMember is null)
            {
                throw new InvalidOperationException(
                    $"{typeof(TEntry)} has no id member of type {typeof(TKey)} to look entries up by");
            }
            return f.Eq(_idMember, id);
        }

        // The entry's id member as the driver maps it: [BsonId], or by convention a member named Id or _id. Called once
        // MongoDB.GetDatabase has registered the conventions: looking the class map up freezes it.
        private static Expression<Func<TEntry, TKey>> IdMember()
        {
            BsonMemberMap id = BsonClassMap.LookupClassMap(typeof(TEntry)).IdMemberMap;
            if (id is null || id.MemberType != typeof(TKey))
            {
                return null;
            }
            ParameterExpression entry = Expression.Parameter(typeof(TEntry), "entry");
            return Expression.Lambda<Func<TEntry, TKey>>(Expression.MakeMemberAccess(entry, id.MemberInfo), entry);
        }

        protected class FieldDefinition<TField>
        {
            public readonly Expression<Func<TEntry, TField>> _expr;
            public readonly Func<TEntry, TField> _compiled;
            
            public FieldDefinition(Expression<Func<TEntry, TField>> field)
            {
                _expr = field;
                _compiled = _expr.Compile();
            }
        }
    }
}