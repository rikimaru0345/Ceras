namespace Ceras.Resolvers
{
    using Formatters;
    using Helpers;
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using System.Linq;

    /// <summary>
    /// Creates formatters for array-types and all types that implement ICollection&lt;&gt;
    /// <para>
    /// Returns null for anything else, which is how a resolver declines and lets the next one try.
    /// </para>
    /// </summary>
    public class CollectionFormatterResolver : IFormatterResolver
    {
        /// <summary>
        /// What <see cref="Ceras.Helpers.Instantiator.Create"/> needs from a formatter it is
        /// handed arguments for: <see cref="Activator"/> is given
        /// <c>BindingFlags.Public | BindingFlags.NonPublic</c>, so both halves of the constructor set
        /// have to stay, and which constructor it will bind is not something a dependency can
        /// narrow down - the closed type is a <c>MakeGenericType</c> result.
        /// </summary>
        const DynamicallyAccessedMemberTypes Constructors =
            DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors;

        /// <summary>
        /// The narrower requirement for the two formatters this resolver constructs with no
        /// arguments at all: with an empty argument list <see cref="Activator"/> can only bind a
        /// parameterless constructor, so that is the whole set worth rooting.
        /// </summary>
        const DynamicallyAccessedMemberTypes ParameterlessConstructors =
            DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.NonPublicConstructors;

        readonly CerasSerializer _ceras;
        Dictionary<Type, IFormatter> _formatterInstances = new Dictionary<Type, IFormatter>();

        internal CollectionFormatterResolver(CerasSerializer ceras)
        {
            _ceras = ceras;
        }

        /// <summary>
        /// The six <see cref="DynamicDependencyAttribute"/>s state the members of the six formatter
        /// families this method closes over a runtime <see cref="Type"/>. None of them can be named
        /// by a compilation: a generated formatter refers to a formatter only as the type of an
        /// injected field, which roots the instantiation and nothing inside it, so every one of
        /// them exists solely as a <c>MakeGenericType</c> result - which is also why the requirement
        /// cannot be written on <paramref name="type"/> with
        /// <see cref="DynamicallyAccessedMembersAttribute"/> ("keep this one closed instantiation's
        /// constructor" is not a statement about a member of a type the trimmer can see). A
        /// dependency on the open definition is the one form that covers every closed construction,
        /// including the ones no compilation has heard of, and it is the same fix as the one
        /// <c>CerasSerializer.GetReferenceFormatter</c> applies to the reference-formatter families.
        /// <para>
        /// The member sets differ per family and the difference is not cosmetic:
        /// </para>
        /// <list type="bullet">
        /// <item><description>
        /// <see cref="ReinterpretArrayFormatter{T}"/>, <see cref="ArrayFormatter{TItem}"/> and
        /// <see cref="CollectionFormatter{TCollection, TItem}"/> are constructed with arguments, so
        /// they need <see cref="Constructors"/> and nothing else: their own
        /// <c>Serialize</c>/<c>Deserialize</c> are already rooted, because the type is reached
        /// through the non-generic <see cref="IFormatter"/> and the virtual
        /// <c>FormatterBase&lt;T&gt;.SerializeUntyped</c> that calls them is.
        /// </description></item>
        /// <item><description>
        /// <see cref="MultiDimensionalArrayFormatter{TItem}"/> needs the constructors *and*
        /// <see cref="DynamicallyAccessedMemberTypes.PublicMethods"/>, and it is the only one of the
        /// six that failed for that reason rather than for a missing constructor. It implements three
        /// extra interfaces - <c>IFormatter&lt;TItem[,]&gt;</c>, <c>IFormatter&lt;TItem[,,]&gt;</c> and
        /// <c>IFormatter&lt;TItem[,,,]&gt;</c> - whose <em>closed</em> constructions appear nowhere in
        /// any compilation, so nothing roots the methods that implement them. The trimmer then drops
        /// an implementation while leaving the interface in the type's interface list, and the failure
        /// is a <see cref="TypeLoadException"/> ("Method 'Serialize' in type
        /// 'Ceras.Formatters.MultiDimensionalArrayFormatter`1' does not have an implementation")
        /// raised from the type load that <c>Instantiator.Create</c> performs - which is why rooting
        /// a constructor alone cannot fix it, and why the members that are needed here are the public
        /// ones rather than the constructor.
        /// </description></item>
        /// <item><description>
        /// <see cref="StackFormatter{TItem}"/> and <see cref="QueueFormatter{TItem}"/> are
        /// constructed with no arguments, so only <see cref="ParameterlessConstructors"/> is asked
        /// for. Their item formatter is injected into a private field by
        /// <c>CerasSerializer.PrepareFormatter</c> through reflection, which is a separate rooting
        /// question this method does not answer.
        /// </description></item>
        /// </list>
        /// </summary>
        [DynamicDependency(Constructors, typeof(ReinterpretArrayFormatter<>))]
        [DynamicDependency(Constructors, typeof(ArrayFormatter<>))]
        [DynamicDependency(Constructors | DynamicallyAccessedMemberTypes.PublicMethods, typeof(MultiDimensionalArrayFormatter<>))]
        [DynamicDependency(ParameterlessConstructors, typeof(StackFormatter<>))]
        [DynamicDependency(ParameterlessConstructors, typeof(QueueFormatter<>))]
        [DynamicDependency(Constructors, typeof(CollectionFormatter<,>))]
        public IFormatter? GetFormatter(Type type)
        {
            //
            // Do we already have an array or collection formatter?
            //
            if (_formatterInstances.TryGetValue(type, out var cached))
                return cached;

            // Assigned only on the paths that create a formatter, so it is non-null from here on.
            IFormatter formatter;

            //
            // Array?
            //
            if (type.IsArray)
            {
                // An array type always has an element type; every use of it below needs a non-null Type.
                var itemType = type.GetElementType() ?? throw new InvalidOperationException($"Array type '{type}' has no element type");
                int rank = type.GetArrayRank();
                var maxCount = itemType == typeof(byte)
                        ? _ceras.Config.SizeLimits.MaxByteArraySize
                        : _ceras.Config.SizeLimits.MaxArraySize;


                if (rank == 1 && (_ceras.Config is CerasRawConfig rawCfg) && rawCfg.UseReinterpretFormatter && ReflectionHelper.IsBlittableType(itemType))
                {
                    // ReinterpretArrayFormatter<> (reinterpret)
                    var formatterType = typeof(ReinterpretArrayFormatter<>).MakeGenericType(itemType);
                    formatter = (IFormatter)Ceras.Helpers.Instantiator.Create(formatterType, maxCount);
                }
                else
                {
                    if (rank == 1)
                    {
                        // ArrayFormatter<>
                        var formatterType = typeof(ArrayFormatter<>).MakeGenericType(itemType);
                        formatter = (IFormatter)Ceras.Helpers.Instantiator.Create(formatterType, _ceras, maxCount);
                    }
                    else if (rank <= 6)
                    {
                        // MultiDimensionalArrayFormatter
                        var formatterType = typeof(MultiDimensionalArrayFormatter<>).MakeGenericType(itemType);
                        formatter = (IFormatter)Ceras.Helpers.Instantiator.Create(formatterType, _ceras, maxCount);
                    }
                    else
                    {
                        // Returned rather than called as a statement: [DoesNotReturn] drives nullable
                        // flow, not reachability, so a bare call would still leave `formatter`
                        // possibly unassigned at the cache write below.
                        return ArrayRankTooHigh(rank);
                    }
                }

                Cache(type, formatter);
                return formatter;
            }


            //
            // Special collection? (Stack, Queue)
            //
            // The dedicated Queue/Stack formatters construct the built-in type directly, so they are only
            // valid for the exact built-in type. A subclass (e.g. MyQueue : Queue<T>) is handled by the
            // general CollectionFormatter below, which constructs the subclass.
            //
            var closedStack = ReflectionHelper.FindClosedType(type, typeof(Stack<>));
            if (closedStack != null && type == closedStack)
            {
                var formatterType = typeof(StackFormatter<>).MakeGenericType(closedStack.GetGenericArguments());
                formatter = (IFormatter)Ceras.Helpers.Instantiator.Create(formatterType);
                Cache(type, formatter);
                return formatter;
            }

            var closedQueue = ReflectionHelper.FindClosedType(type, typeof(Queue<>));
            if (closedQueue != null && type == closedQueue)
            {
                var formatterType = typeof(QueueFormatter<>).MakeGenericType(closedQueue.GetGenericArguments());
                formatter = (IFormatter)Ceras.Helpers.Instantiator.Create(formatterType);
                Cache(type, formatter);
                return formatter;
            }

            // The collection shapes the owner has decided Ceras does not support — ReadOnlyCollection<T> /
            // ReadOnlyDictionary<K,V> (the built-in types and every subclass) and every List<T> /
            // Dictionary<K,V> subclass — get no formatter here, and none anywhere else either.
            //
            // This is the one place the raw/transient serializer resolves *every* collection, whatever
            // position the type is reached through: a root value, a declared member, a value behind an
            // object slot, or the type a payload names while it is being read. Refusing here is therefore
            // what makes the refusal hold on the read side too, which the per-position checks cannot (a
            // value arriving in a slot is checked on the way *in*, by name, not on the way out). The
            // predicate matches a *derived* type only, so the exact built-in List<T>/Dictionary<TKey,TValue>
            // keeps the CollectionFormatter below, and the message is the one sentence the policy states
            // so this path and the banned-type paths cannot describe the same refusal two ways.
            if (Ceras.Format.UnsupportedCollectionPolicy.IsUnsupported(type))
                throw new BannedTypeException(Ceras.Format.UnsupportedCollectionPolicy.Describe(type, "a Ceras serializer"));

            //
            // Collection?
            //
            // If it implements ICollection, we can serialize it!
            var closedCollection = ReflectionHelper.FindClosedType(type, typeof(ICollection<>));

            // If the type really implements some kind of ICollection, we can create a CollectionFormatter for it
            if (closedCollection != null)
            {
                var itemType = closedCollection.GetGenericArguments()[0];

                // Use the general case collection formatter
                var formatterType = typeof(CollectionFormatter<,>).MakeGenericType(type, itemType);
                formatter = (IFormatter)Ceras.Helpers.Instantiator.Create(formatterType, _ceras);

                Cache(type, formatter);
                return formatter;
            }

            // Neither an array nor an ICollection<T>: decline, so the next resolver is asked.
            return null;
        }

        [DoesNotReturn]
        private static IFormatter ArrayRankTooHigh(int rank)
        {
            throw new InvalidOperationException("Multi-dimensional array of rank " + rank + " is not yet supported, please open an issue on github");
        }

        /// <summary>
        /// Publishes a formatter instance this resolver built, and tells the serializer about it.
        /// <para>
        /// This is the one resolver that caches the instances it builds, and it matters to a failed
        /// preparation: the array and collection formatters take the item's reference formatter in
        /// their constructor, so an instance published while a preparation is in flight holds a
        /// formatter that preparation was in the middle of building. Every other formatter cache in
        /// this assembly is the serializer's own, and a refusal unwinds those - but this one is the
        /// resolver's, and the next attempt for the same type would be handed the same half-built
        /// instance by the line at the top of <see cref="GetFormatter"/>. So the write is recorded
        /// the same way, and the refusal takes the entry back with it.
        /// </para>
        /// <para>
        /// Nothing is recorded when no preparation is in flight, and that is not a gap: an instance
        /// built outside a preparation can only have captured formatters that were complete when it
        /// took them (there is nothing in flight to capture), so it stays cached correctly.
        /// </para>
        /// <para>
        /// Whether a retained instance can be used stale is a separate question, and this is not a
        /// proof that it cannot be: PrepareFormatter resolves an injected formatter field again on
        /// every preparation, so for every formatter this resolver builds today the refusal is
        /// re-raised before the retained instance gets to write - but that is a property of those
        /// formatters, not of this cache. The rollback is here so that the rule CerasSerializer's
        /// preparation transaction states - nothing published during a failed preparation survives
        /// it - holds for this cache too, instead of resting on a property of the formatters that
        /// happen to live in it today.
        /// </para>
        /// </summary>
        private void Cache(Type type, IFormatter formatter)
        {
            _ceras.RecordResolverFormatterInstance(_formatterInstances, type);
            _formatterInstances[type] = formatter;
        }
    }
}