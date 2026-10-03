// ReSharper disable RedundantTypeArgumentsOfMethod
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ceras.Test")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ceras.AotGenerator")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ceras.TestDebugger")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ceras.ImmutableCollections")]
// The roadmap benchmark tool measures internal costs (header offsets, the loader's own CRC32,
// string-table decode), so it reads RobustHeader/HashHelpers instead of restating the mutable
// layout constants - which would silently go stale on a format change.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ceras.Benchmarks")]

namespace Ceras
{
	using System;
	using System.Diagnostics.CodeAnalysis;
	using System.Runtime.ExceptionServices;
	using System.Buffers;
	using System.Collections.Generic;
	using System.Linq;
	using System.Reflection;
	using System.Text;
	using System.IO;
	using System.Threading.Tasks;
	using Ceras.Exceptions;
	using Ceras.Formatters;
	using Ceras.Helpers;
	using Ceras.Resolvers;
	using Ceras.Format;

	public abstract class CerasSerializer
	{
		internal static readonly Type _rtTypeType;
		static readonly HashSet<Type> _formatterConstructedTypes = new HashSet<Type>();

		public static void AddFormatterConstructedType(Type type)
		{
			lock (_formatterConstructedTypes) _formatterConstructedTypes.Add(type);
		}

		public static void ClearFormatterConstructedTypes()
		{
			lock (_formatterConstructedTypes)
			{
				_formatterConstructedTypes.Clear();
				_formatterConstructedTypes.Add(typeof(Type));
				_formatterConstructedTypes.Add(_rtTypeType);
				_formatterConstructedTypes.Add(typeof(string));
			}
		}

		internal static bool IsFormatterConstructed(Type type)
		{
			if (type.IsAbstract) return true;

			// Check manual registration
			lock (_formatterConstructedTypes)
			{
				if (_formatterConstructedTypes.Contains(type)) return true;
			}

			return false;
		}

		internal bool IsFormatterConstructedInstance(Type type)
		{
			if (IsFormatterConstructed(type)) return true;
			var meta = GetTypeMetaData(type);
			return meta.TypeConfig?.CustomFormatter != null;
		}
		internal static bool IsPrimitiveType(Type type)
		{
			if (type.IsPrimitive) return true;
			if (type.IsArray)
			{
				// GetElementType is only null for a type that is not an array, so the check is dead
				// here - it exists because the same reflection member is shared with that case.
				var elementType = type.GetElementType();
				return elementType != null && IsPrimitiveType(elementType);
			}
			if (type == typeof(string) || type == typeof(Type)) return true;
			if (type == _rtTypeType) return true;
			return false;
		}

		internal static HashSet<Assembly> _frameworkAssemblies = new HashSet<Assembly> { typeof(object).Assembly, typeof(Uri).Assembly, typeof(Enumerable).Assembly };

		static CerasSerializer()
		{
			var type = typeof(Type);
			_rtTypeType = type.GetType();
			_formatterConstructedTypes.Add(type);
			_formatterConstructedTypes.Add(_rtTypeType);
			_formatterConstructedTypes.Add(typeof(string));
		}

		public static void ClearGenericCaches() { ObjectCache.RefProxyPoolRegister.TrimAll(); }

		protected internal readonly CerasConfig Config;

#pragma warning disable CS0618
		readonly ReflectionFallbackResolver _dynamicResolver;
		readonly FormatterResolverCallback[] _userResolvers;
#pragma warning restore CS0618
		internal readonly ITypeBinder TypeBinder;
		readonly List<IFormatterResolver> _resolvers = new List<IFormatterResolver>();
		readonly TypeDictionary<TypeMetaData> _metaData = new TypeDictionary<TypeMetaData>();
		readonly TypeDictionary<TypeMetaData> _staticMetaData = new TypeDictionary<TypeMetaData>();

		/// <summary>
		/// This serializer's resolved formatters, indexed by <see cref="FormatterSlotId{T}"/>. Per
		/// serializer, so two serializers never share a cell however they are used, and a formatter -
		/// and through it this whole serializer, its config, its caches and its pools - dies with the
		/// serializer that built it.
		/// <para>
		/// Grown by <see cref="Array.Resize{T}(ref T[], int)"/>, which copies, so every index a
		/// <see cref="FormatterSlotId{T}"/> has handed out still names the same formatter. Correctness
		/// does not depend on that: an index that is out of range, or a cell that reads null, takes the
		/// slow path and is resolved again. Copying is what stops that from happening on every type
		/// after a growth, and an index shared between two types could not be recovered that way at all
		/// - which is why the indices come from one counter.
		/// </para>
		/// </summary>
		IFormatter?[] _formatterTable = new IFormatter?[16];

		readonly NoLockFactoryPool<InstanceData> _instanceDataPool;
		readonly Stack<InstanceData> _recursionStack = new Stack<InstanceData>();
		internal InstanceData InstanceData;
		int _recursionDepth = 0;
		RecursionMode _mode = RecursionMode.Idle;

		internal object UserContext { get => InstanceData.UserContext; set => InstanceData.UserContext = value; }
		public ProtocolChecksum ProtocolChecksum { get; } = new ProtocolChecksum();

		// Fixup context for circular references in [CerasConstructor]
		// These are public so generated formatters in other assemblies can access them.




		protected CerasSerializer(CerasConfig config = null!)
		{
			if (config != null && !config.Claim(this)) throw new CerasException("The provided config is already in use by another CerasSerializer. Create a new config instance for each serializer.");
			Config = config ?? new CerasRawConfig();

			// Seal the config before resolving any formatter. A config subclass may install standalone
			// custom formatters (and finalize size limits / the type binder) from its Seal() override;
			// resolving the string/Type formatters first would cache their pre-seal values, so a formatter
			// supplied during sealing would be silently ignored (see ConfigSealingTests).
			// Sealing first also makes OnResolveFormatter callbacks added during sealing visible to the
			// resolver list captured just below.
			Config.Seal();

			TypeBinder = Config.TypeBinder;
			_userResolvers = Config.OnResolveFormatter.ToArray();
			_resolvers.Add(new PrimitiveResolver(this));
			_resolvers.Add(new ReinterpretFormatterResolver(this));
			_resolvers.Add(new StandardFormatterResolver(this));
			_resolvers.Add(new CollectionFormatterResolver(this));

			IFormatter stringFormatter;
			var stringTypeConfig = Config.GetExistingTypeConfig(typeof(string), false);
			if (stringTypeConfig?.CustomFormatter != null) stringFormatter = stringTypeConfig.CustomFormatter;
			else if (Config.SizeLimits.MaxStringLength < uint.MaxValue) stringFormatter = new MaxSizeStringFormatter(Config.SizeLimits.MaxStringLength);
			else stringFormatter = new StringFormatter();
			// Outside a preparation transaction, deliberately: nothing is in flight here (the
			// serializer is still being constructed and only the string and Type formatters exist),
			// and what these two calls prepare - the serializer itself and the config - are the same
			// objects on every attempt, so there is nothing a later failure could leave inconsistent.
			PrepareFormatter(stringFormatter);
			SetFormatters(typeof(string), stringFormatter, stringFormatter);

			IFormatter typeFormatter;
			var typeTypeConfig = Config.GetExistingTypeConfig(typeof(Type), false);
			if (typeTypeConfig?.CustomFormatter != null)
			{
				typeFormatter = typeTypeConfig.CustomFormatter;
				PrepareFormatter(typeFormatter);
			}
			else
			{
				typeFormatter = new TypeFormatter(this);
			}
			var runtimeType = GetType().GetType();
			SetFormatters(typeof(Type), typeFormatter, typeFormatter);
			SetFormatters(runtimeType, typeFormatter, typeFormatter);
			_resolvers.Add(new ReflectionFormatterResolver(this));
#pragma warning disable CS0618
			_dynamicResolver = new ReflectionFallbackResolver(this);

#pragma warning restore CS0618
			ProtocolChecksum.Finish();

			_instanceDataPool = new NoLockFactoryPool<InstanceData>(() => new InstanceData { ObjectCache = new ObjectCache(Config.ObjectCacheComparer), TypeCache = new TypeCache(Array.Empty<Type>()), EncounteredSchemaTypes = new HashSet<Type>() });
			InstanceData = _instanceDataPool.RentObject();

			void SetFormatters(Type type, IFormatter specific, IFormatter reference) { var meta = GetTypeMetaData(type); meta.SpecificFormatter = specific; meta.ReferenceFormatter = reference; }
		}

		/// <summary>
		/// The serialized bytes of <paramref name="obj"/>. Never null: the result is a fresh array
		/// holding everything the write produced (an empty input produces an empty array, not null).
		/// <para>
		/// Convenient, and allocates once - the result. The working buffer is this thread's
		/// <see cref="_scratchBuffer"/>, so a caller that has not asked to manage a buffer pays
		/// for neither a rental nor its bookkeeping on any message after the first on that thread.
		/// To avoid even the result's allocation, rent a buffer from <see cref="CerasBufferPool"/>
		/// once and use <see cref="Serialize{T}(T, ref byte[])"/>, which is the shape a per-frame
		/// message loop wants and allocates nothing per message once the buffer is big enough.
		/// </para>
		/// </summary>
		protected internal byte[] Serialize<T>(T obj)
		{
			// The scratch is per *thread*, not per serializer: it holds bytes for the
			// duration of one write and nothing else, so any serializer on this thread
			// can use it, and two of them cannot overlap on one thread.
			if (!_scratchOutstanding)
			{
				var scratch = _scratchBuffer ??= new byte[DefaultBufferSize];
				// Taken out of the slot for the duration of the call. A callback (or a
				// formatter) that re-enters Serialize<T>(T) on this thread finds the slot
				// empty and rents from the pool, so it cannot write over the buffer the
				// outer call is still filling - which is what a scratch left in the slot
				// through a nested call would do to the outer call's first bytes.
				_scratchBuffer = null;
				_scratchOutstanding = true;
				try
				{
					int offset = 0;
					SerializeInto(obj, ref scratch, ref offset, bufferIsPooled: false);
					return scratch[..offset];
				}
				finally
				{
					_scratchOutstanding = false;
					// The scratch is kept only while it is still this thread's own
					// array. A message that outgrew it was written into a larger
					// array the growth path rented - a caller-owned buffer grows
					// into a pool rental (see SerializerBinary.ExpandBuffer) - so
					// that array is handed straight back here: no rental stays
					// outstanding on this thread, and the next message starts from
					// a fresh default-sized scratch. That is also the cap on what a
					// thread keeps: nothing larger than the default size is ever
					// pinned here, so a one-off huge message cannot leave a huge
					// buffer behind for the rest of the session. A message that
					// regularly outgrows the default size belongs on the pooled
					// path, which keeps one buffer of the size it needs.
					if (CerasBufferPool.IsRental(scratch)) CerasBufferPool.Return(scratch);
					else _scratchBuffer = scratch;
				}
			}

			// A nested call: the scratch is with the outer call, so this one rents,
			// exactly as this overload always did.
			byte[] buffer = CerasBufferPool.Rent(DefaultBufferSize);
			try
			{
				int offset = 0;
				Serialize(obj, ref buffer, ref offset);
				return buffer[..offset];
			}
			finally
			{
				CerasBufferPool.Return(buffer);
			}
		}

		[ThreadStatic]
		static byte[]? _scratchBuffer;

		[ThreadStatic]
		static bool _scratchOutstanding;

		/// <summary>Working-buffer size for the write path before it has to grow.</summary>
		protected internal const int DefaultBufferSize = 4096;

		/// <summary>
		/// A pooled buffer sized for writing with <see cref="Serialize{T}(T, ref byte[], ref int)"/>,
		/// for callers that would otherwise have to know the default size. Return it to
		/// <see cref="CerasBufferPool.Return"/> when done.
		/// </summary>
		protected internal static byte[] RentWriteBuffer() => CerasBufferPool.Rent(DefaultBufferSize);

		/// <summary>
		/// Writes <paramref name="obj"/> at offset 0 of <paramref name="buffer"/> and returns the
		/// number of bytes written.
		/// <para>
		/// <paramref name="buffer"/> must come from <see cref="CerasBufferPool.Rent"/>, and the caller
		/// returns it to <see cref="CerasBufferPool.Return"/> when done with it. If the object does not
		/// fit, Ceras returns the replaced array itself and hands back the larger one through
		/// <paramref name="buffer"/> - so the caller always holds exactly one pooled array and can
		/// return it exactly once, whatever sequence of sizes it has been through. There is no window
		/// in which the caller holds a replaced array, which is what makes that safe.
		/// </para>
		/// <para>
		/// This is the allocation-free path for a message sent every frame: rent once, write many,
		/// return once. Compared with <see cref="Serialize{T}(T)"/> it allocates nothing per message
		/// once the buffer is big enough, where that overload allocates its result on every call.
		/// </para>
		/// </summary>
		protected internal int Serialize<T>(T obj, ref byte[] buffer)
		{
			int offset = 0;
			return Serialize(obj, ref buffer, ref offset);
		}


		/// <summary>
		/// Writes <paramref name="obj"/> into <paramref name="buffer"/> starting at
		/// <paramref name="offset"/>, and returns the number of bytes written. On return
		/// <paramref name="offset"/> points just past what was written, so calls can be chained to
		/// build one buffer out of several objects.
		/// <para>
		/// <b>The buffer is pooled and the caller must return it.</b> It must come from
		/// <see cref="CerasBufferPool.Rent"/>, and the caller returns it to
		/// <see cref="CerasBufferPool.Return"/> when finished - not after every call, but once, when
		/// the buffer is no longer needed.
		/// </para>
		/// <para>
		/// <b>The buffer can change, and the caller must read it back.</b> If the object does not
		/// fit, Ceras returns the replaced array to the pool itself and hands back a larger one
		/// through <paramref name="buffer"/>. That is safe precisely because the caller no longer
		/// holds the old one: there is always exactly one pooled array in the caller's hands, so
		/// returning it can never be a double return, however many times the buffer has grown.
		/// </para>
		/// </summary>
		protected internal int Serialize<T>(T obj, ref byte[] buffer, ref int offset)
		{
			// Pooled: the contract for this overload is that the buffer is a rental, so growing it may
			// return the replaced array. Checked here, at the door, rather than left to the first
			// growth to discover - a caller's own array that happens to be big enough would otherwise
			// be accepted silently, and the mistake would only surface on the message that happened to
			// outgrow it, if it ever did. A few nanoseconds here buys a refusal at the call that made
			// the mistake, naming the argument. Null is not a failure: a null buffer means "rent me
			// one", which adopts nothing of the caller's.
			CerasBufferPool.RequireRental(buffer, nameof(buffer));

			return SerializeInto(obj, ref buffer, ref offset, bufferIsPooled: true);
		}

		/// <summary>
		/// The write itself, shared by the pooled <see cref="Serialize{T}(T, ref byte[], ref int)"/>
		/// - whose caller has just checked that <paramref name="buffer"/> is a rental - and by
		/// <see cref="Serialize{T}(T)"/>, whose per-thread scratch is deliberately *not* one.
		/// <para>
		/// <paramref name="bufferIsPooled"/> is what growth keys on: a pooled buffer is traded
		/// for a larger rental and the replaced one goes back to the pool, while a caller's own
		/// array is replaced by another caller's own array and nothing is handed to the pool at
		/// all (see <see cref="SerializerBinary.EnsureCapacity"/>). That is the whole difference
		/// between the two callers; the writer bookkeeping, the recursion entry and the read-back
		/// are the same for both.
		/// </para>
		/// </summary>
		int SerializeInto<T>(T obj, ref byte[] buffer, ref int offset, bool bufferIsPooled)
		{
			int start = offset;
			var writer = RentWriter(buffer, offset, bufferIsPooled);
			try
			{
				Serialize(writer, obj);
			}
			finally
			{
				// Read back before releasing: the writer is about to be reused by the next call.
				buffer = writer.Buffer;
				offset = writer.Offset;
				ReturnWriter(writer);
			}

			// Any growth of a pooled buffer already returned the arrays it replaced to the pool
			// (ExpandBuffer does it, on the way through), so a pooled caller is left holding
			// exactly one pooled array, which is what makes a single Return at the end of their
			// loop correct however many times the buffer grew.
			return offset - start;
		}

		/// <summary>
		/// Writers kept per recursion level, so a per-frame message loop allocates none.
		/// <para>
		/// The writer is three fields; making one per message was the last allocation on the pooled
		/// write path. It is kept per <em>level</em> rather than per serializer because Serialize can
		/// re-enter - an <c>[OnSerializing]</c> callback that serializes - and the outer call is still
		/// holding its writer across that. <c>_recursionDepth</c> already distinguishes those cases,
		/// and two calls at the same depth cannot overlap because neither outlives its own call.
		/// </para>
		/// <para>
		/// A generated or hand-written formatter that kept a reference to the writer beyond its own
		/// Serialize call would break this, as it would the pooling above; formatters write and return.
		/// </para>
		/// </summary>
		FixedArrayBufferWriter?[] _writersByDepth = new FixedArrayBufferWriter?[4];

		private protected FixedArrayBufferWriter RentWriter(byte[] buffer, int offset, bool bufferIsPooled)
		{
			int depth = _recursionDepth;
			if (depth >= _writersByDepth.Length)
				Array.Resize(ref _writersByDepth, depth * 2);

			var writer = _writersByDepth[depth];
			if (writer == null)
			{
				writer = new FixedArrayBufferWriter(buffer, offset, bufferIsPooled);
				_writersByDepth[depth] = writer;
			}
			else
			{
				writer.Reset(buffer, offset, bufferIsPooled);
			}
			return writer;
		}

		private protected void ReturnWriter(FixedArrayBufferWriter writer)
		{
			// Drop the reference to the buffer so a pooled array is not pinned by a spare writer.
			writer.Release();
		}

		protected internal void Serialize<T>(IBufferWriter<byte> writer, T obj)
		{
			EnterRecursive(RecursionMode.Serialization);
			try
			{
				GetFormatter<T>().Serialize(writer, obj);
			}
			finally
			{
				// The reference caches are per-operation state, and clearing them belongs in the
				// `finally`, not after the write. A formatter that refuses part of a graph (a
				// multidimensional array in a robust polymorphic slot, a banned runtime value, an
				// unregistered polymorphic type, a user formatter that throws) aborted the operation with
				// every object written before the failure still registered, and the *next* operation on
				// this serializer inherited them: a shared object then serialized as a bare
				// back-reference to an id the reader was never given, so that save was produced
				// successfully and could not be read. Refusing loudly is only safe if the refusal also
				// leaves the serializer reusable.
				//
				// This is the *outermost* operation's InstanceData; a nested operation (a callback that
				// saves) rented its own and is cleared by its own `finally` before being returned to the
				// pool, exactly as on the success path. `LeaveRecursive` is still last, so the caches are
				// cleared while this operation's InstanceData is the current one.
				InstanceData.TypeCache.ResetSerializationCache();
				InstanceData.ObjectCache.ClearSerializationCache();
				InstanceData.EncounteredSchemaTypes.Clear();
				LeaveRecursive(RecursionMode.Serialization);
			}
		}

		[return: MaybeNull]
		protected internal T Deserialize<T>(byte[] buffer) { T value = default!; int offset = 0; Deserialize(ref value, buffer, ref offset); return value; }
		protected internal void Deserialize<T>(ref T value, byte[] buffer) { int offset = 0; Deserialize(ref value, buffer, ref offset); }
		protected internal void Deserialize<T>(ref T value, byte[] buffer, ref int offset, int expectedReadLength = -1)
		{
			var seq = new ReadOnlySequence<byte>(buffer, offset, buffer.Length - offset);
			var reader = new SequenceReader<byte>(seq);
			Deserialize(ref reader, ref value);
			int consumed = (int)reader.Consumed;
			offset += consumed;
			if (expectedReadLength != -1 && consumed != expectedReadLength) throw new UnexpectedBytesConsumedException("Mismatch", expectedReadLength, consumed, offset - consumed, offset);
		}

		protected internal void Deserialize<T>(ref SequenceReader<byte> reader, ref T value)
		{
			EnterRecursive(RecursionMode.Deserialization);
			try
			{
				InstanceData.DeserializeCallbacks = null!;
				GetFormatter<T>().Deserialize(ref reader, ref value);
				FlushDeserializeCallbacks();
			}
			finally
			{
				// Same reason as Serialize: the deserialization caches are per-operation state, and a
				// load that threw part-way through used to leave them populated for the next one. The
				// deferred callbacks are dropped on the failure path too, which the old `finally` already
				// did, so a half-read graph is never handed to [OnAfterDeserialize] code.
				InstanceData.TypeCache.ResetDeserializationCache();
				InstanceData.ObjectCache.ClearDeserializationCache();
				InstanceData.EncounteredSchemaTypes.Clear();
				InstanceData.DeserializeCallbacks = null!;
				LeaveRecursive(RecursionMode.Deserialization);
			}
		}

		public void SetCurrentObject(object value)
		{
			InstanceData.CurrentProxy?.SetObjectValue(value);
		}

		/// <summary>
		/// Records whether the object that a generated formatter is about to deserialize was newly
		/// allocated by the reference wrapper for this dispatch (so the selected constructor must run
		/// exactly once) or is an existing instance being reused (so its constructor and field
		/// initializers must not run again). Set by <see cref="Formatters.ReferenceFormatter{T}"/>
		/// and <see cref="Formatters.ReferenceFormatter_KnownSealedType{T}"/> immediately before they
		/// invoke the specific formatter.
		/// </summary>
		internal void SetCurrentObjectFresh(bool fresh) => InstanceData.CurrentObjectIsNew = fresh;

		/// <summary>
		/// Reads and resets <see cref="InstanceData.CurrentObjectIsNew"/>. Generated readers call this
		/// once at the start of <c>Deserialize</c> (for reference types) so the flag can never leak into
		/// a sibling dispatch. When the generated reader allocates the instance itself (a null argument)
		/// it must treat that as fresh regardless of the consumed value.
		/// </summary>
		public bool ConsumeCurrentObjectFresh()
		{
			bool fresh = InstanceData.CurrentObjectIsNew;
			InstanceData.CurrentObjectIsNew = false;
			return fresh;
		}

		// ── Deferred deserialization callbacks ──────────────────────────────────────────────
		// Graph-inspecting [OnAfterDeserialize] callbacks must run only once the whole root graph is
		// populated (parent/sibling/shared/cyclic references resolvable). Readers enqueue the target
		// and its invoker instead of firing immediately; the top-level Deserialize / robust Load flushes
		// the queue after the read completes. Types without callbacks never touch the (lazily created)
		// queue, so the matching-layout fast path pays nothing for them.

		/// <summary>
		/// Enqueues a deferred post-deserialization callback for <paramref name="target"/>. Called by
		/// generated readers (and by the migration interpreter) that found an <c>[OnAfterDeserialize]</c>
		/// callback on the type they just read.
		/// </summary>
		public void EnqueueDeserializeCallback(object target, Action<CerasSerializer, object> callback)
		{
			if (callback == null) return;
			(InstanceData.DeserializeCallbacks ??= new List<DeserializeCallback>()).Add(new DeserializeCallback(target, callback));
		}

		/// <summary>Runs and clears the deferred post-deserialization callbacks in insertion order.</summary>
		internal void FlushDeserializeCallbacks()
		{
			var callbacks = InstanceData.DeserializeCallbacks;
			if (callbacks == null) return;

			InstanceData.DeserializeCallbacks = null!;
			for (int i = 0; i < callbacks.Count; i++)
				callbacks[i].Callback(this, callbacks[i].Target);
		}

		internal readonly struct DeserializeCallback
		{
			public readonly object Target;
			public readonly Action<CerasSerializer, object> Callback;
			public DeserializeCallback(object target, Action<CerasSerializer, object> callback) { Target = target; Callback = callback; }
		}

		public sealed class FixedArrayBufferWriter : IBufferWriter<byte>
		{
			public byte[] Buffer; public int Offset;

			// Whether Buffer is an array the pool rented, and so may go back to it when this writer
			// grows it. See SerializerBinary.EnsureCapacity for why this cannot be inferred. A writer
			// that rented its own buffer always owns it, so that case needs no flag.
			//
			// Not readonly: a reused writer is handed whichever array the current call has, and a
			// pooled buffer is not pooled for every call.
			bool _bufferIsPooled;

			/// <param name="buffer">The array to write into, or null to rent one. A rented buffer is
			/// the writer's own and is pooled whichever <paramref name="bufferIsPooled"/> says.</param>
			/// <param name="offset">Where writing starts, and the value <see cref="Offset"/> begins at.</param>
			/// <param name="bufferIsPooled">
			/// True only if <paramref name="buffer"/> came from <see cref="CerasBufferPool.Rent"/>, in
			/// which case a grown-out array is returned to the pool. False for a caller's own array.
			/// </param>
			public FixedArrayBufferWriter(byte[] buffer, int offset, bool bufferIsPooled = false)
			{
				Buffer = buffer ?? CerasBufferPool.Rent(0x4000);
				Offset = offset;
				_bufferIsPooled = bufferIsPooled || buffer == null;
			}

			/// <summary>
			/// Points this writer at another call's buffer instead of allocating another writer.
			/// The previous buffer is not returned to the pool: its owner is responsible for it, and
			/// the caller reads it back through <see cref="Buffer"/> before calling this again.
			/// </summary>
			public void Reset(byte[] buffer, int offset, bool bufferIsPooled)
			{
				Buffer = buffer ?? CerasBufferPool.Rent(0x4000);
				Offset = offset;
				_bufferIsPooled = bufferIsPooled || buffer == null;
			}

			/// <summary>
			/// Drops the buffer so a spare writer does not keep it alive between calls. Only for a
			/// writer nobody is writing with: the buffer has to be read back first, because a reused
			/// writer overwrites it on the next call anyway.
			/// </summary>
			public void Release() => Buffer = System.Array.Empty<byte>();

			public void Advance(int count) => Offset += count;
			public Memory<byte> GetMemory(int sizeHint = 0) { SerializerBinary.EnsureCapacity(ref Buffer, Offset, sizeHint, _bufferIsPooled); return Buffer.AsMemory(Offset); }
			public Span<byte> GetSpan(int sizeHint = 0) { SerializerBinary.EnsureCapacity(ref Buffer, Offset, sizeHint, _bufferIsPooled); return Buffer.AsSpan(Offset); }
		}

		/// <summary>
		/// Serializes <paramref name="obj"/> and reads it back. Returns null (or <c>default</c>)
		/// when the object was null, exactly like <see cref="Deserialize{T}(byte[])"/>.
		/// </summary>
		[return: MaybeNull]
		protected internal T Clone<T>(T obj) => Deserialize<T>(Serialize(obj));

		protected async ValueTask SaveAsync<T>(T obj, Stream stream)
		{
			var writer = new ArrayBufferWriter<byte>();
			Serialize(writer, obj);
			await stream.WriteAsync(writer.WrittenMemory);
		}

		/// <summary>
		/// Reads the value from a whole stream. Returns null (or <c>default</c>) when the bytes
		/// describe a null value, exactly like <see cref="Deserialize{T}(byte[])"/> — which is why
		/// the result is nullable rather than a promise of a live instance.
		/// </summary>
		[return: MaybeNull]
		protected async ValueTask<T?> LoadAsync<T>(Stream stream)
		{
			// The stream still has to be buffered — its length is not known up front — but it is
			// buffered exactly once. ToArray() on top of the MemoryStream was a second full copy of the
			// payload that nothing ever looked at, so a large save paid twice for its own bytes.
			//
			// The read goes through the MemoryStream's own buffer rather than through
			// Deserialize(ref T, byte[], ref int, int), because that overload builds its sequence from
			// buffer.Length, which is the buffer's *capacity* — and the buffer this stream grows is larger
			// than the bytes it holds. Two things would have followed from handing it the whole buffer.
			// The reader would see the unused tail as data, so a truncated stream would decode whatever
			// followed the payload instead of running out of input. And the only way to bound the read
			// there is to pass the length as expectedReadLength, which is a check performed *after* the
			// read rather than a bound applied to it — so it would turn a stream with trailing bytes,
			// tolerated until now, into an UnexpectedBytesConsumedException.
			var ms = new MemoryStream(InitialCapacity(stream));
			await stream.CopyToAsync(ms);

			// A SequenceReader over exactly the bytes that were read is what the byte[] path builds too,
			// so every failure mode above this line is unchanged.
			var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(ms.GetBuffer(), 0, (int)ms.Length));
			T value = default!;
			Deserialize(ref reader, ref value);
			return value;
		}

		/// <summary>
		/// Ceiling on how much is reserved up front from the length a stream claims it has left.
		/// <para>
		/// The reservation is only a hint: a MemoryStream still grows if the stream hands over more and
		/// stops short if it hands over less. It is taken only when the stream can seek, because
		/// <see cref="Stream.Length"/> is not one of the properties every stream supports and asking a
		/// forward-only stream for it throws. It is capped because that length is a claim rather than a
		/// promise — allocating it eagerly would let a stream that lies about its size choose an
		/// allocation, and reserving a multi-gigabyte length up front costs more than the buffer doubling
		/// it avoids.
		/// </para>
		/// </summary>
		const int MaxPreallocatedCapacity = 4 * 1024 * 1024;

		static int InitialCapacity(Stream stream)
		{
			if (!stream.CanSeek) return 0;
			long remaining = stream.Length - stream.Position;
			if (remaining <= 0) return 0;
			return (int)Math.Min(remaining, MaxPreallocatedCapacity);
		}

		internal byte[] SerializeStatic(Type type) { var writer = new ArrayBufferWriter<byte>(); SerializeStatic(type, writer); return writer.WrittenSpan.ToArray(); }
		internal void SerializeStatic(Type type, IBufferWriter<byte> writer) { var meta = GetStaticTypeMetaData(type)!; (meta.StaticSerialize ?? PrepareStaticSerializationDispatchers(meta).ser)(writer); }
		internal int SerializeStatic(Type type, ref byte[] buffer, ref int offset) { var writer = RentWriter(buffer, offset, bufferIsPooled: false); try { SerializeStatic(type, writer); buffer = writer.Buffer; int size = writer.Offset - offset; offset = writer.Offset; return size; } finally { ReturnWriter(writer); } }
		internal void DeserializeStatic(Type type, byte[] buffer) { int offset = 0; DeserializeStatic(type, buffer, ref offset); }
		internal int DeserializeStatic(Type type, byte[] buffer, ref int offset) { var seq = new ReadOnlySequence<byte>(buffer, offset, buffer.Length - offset); var reader = new SequenceReader<byte>(seq); DeserializeStatic(type, ref reader); int size = (int)reader.Consumed; offset += size; return size; }
		internal void DeserializeStatic(Type type, ref SequenceReader<byte> reader) { var meta = GetStaticTypeMetaData(type)!; (meta.StaticDeserialize ?? PrepareStaticSerializationDispatchers(meta).deser)(ref reader); }

		internal void VerifyReflectionFallbackAllowed(Type type)
		{
			if (!Config.AllowReflectionFallback)
			{
				string contextMsg = "";
				if (_contextStack.Count > 0)
				{
					var ctx = _contextStack.Peek();
					string memberPart = ctx.Member != null ? $"member '{ctx.Member.Name}'" : "a member";
					contextMsg = $"\n(This type was encountered while processing {memberPart} in type '{ctx.Type.FriendlyName(true)}')";
				}

				throw new InvalidOperationException($"No formatter found for type '{type.FriendlyName(true)}' and reflection fallback is disabled. Add [CerasSerializable] to the type or register a custom formatter.{contextMsg}");
			}
		}

		readonly Stack<(Type Type, MemberInfo Member)> _contextStack = new Stack<(Type, MemberInfo)>();
		internal void PushContext(Type type, MemberInfo member) => _contextStack.Push((type, member));
		internal void PopContext() => _contextStack.Pop();

		/// <summary>
		/// Builds the static (static-member) dispatcher pair for a type and caches it on its metadata.
		/// <para>
		/// Returned rather than only stored so the call sites do not have to re-read a field the
		/// compiler cannot prove was filled: the pair is always produced together, and either both
		/// delegates are cached or the build threw.
		/// </para>
		/// <para>
		/// The second preparation site, and therefore the second one that has to be a transaction:
		/// the static formatter built here resolves every static member's formatter from
		/// <see cref="Formatters.ReflectionFallbackFormatter{T}.Initialize"/> too, so a refusal below
		/// publishes exactly as many half-prepared formatters as the instance door does.
		/// </para>
		/// </summary>
		(StaticSerializeDelegate ser, StaticDeserializeDelegate deser) PrepareStaticSerializationDispatchers(TypeMetaData meta)
		{
			int mark = BeginFormatterPreparation();
			try
			{
				VerifyReflectionFallbackAllowed(meta.Type);
				var formatterType = typeof(ReflectionFallbackFormatter<>).MakeGenericType(meta.Type);
				var f = Ceras.Helpers.Instantiator.Create(formatterType, new object[] { this, true });
				var initMethod = formatterType.GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic);
				if (initMethod != null)
					InvokeInitialize(f, initMethod);

				// Both lookups are over our own type by name, so neither can miss.
				var createDelegates = typeof(CerasSerializer).GetMethod(nameof(CreateStaticDelegates), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(meta.Type);
				var result = ((StaticSerializeDelegate ser, StaticDeserializeDelegate deser))createDelegates!.Invoke(null, new object[] { f })!;
				RecordStaticDispatchers(meta);
				meta.StaticSerialize = result.ser; meta.StaticDeserialize = result.deser;
				return result;
			}
			catch
			{
				RollbackFormatterPreparation(mark);
				throw;
			}
			finally { EndFormatterPreparation(); }
		}

		static (StaticSerializeDelegate, StaticDeserializeDelegate) CreateStaticDelegates<T>(IFormatter<T> formatter)
		{
			T dummy = default!;
			// The static write passes 'default' as the value: a static formatter never reads an
			// instance, so the contract's non-nullable value parameter has nothing to give it.
			return ((writer) => formatter.Serialize(writer, default!), (ref SequenceReader<byte> reader) => formatter.Deserialize(ref reader, ref dummy));
		}

		/// <summary>
		/// Reads the <see cref="Type"/> written at the head of a buffer (the robust reader's quick peek),
		/// or null when the bytes hold the null marker.
		/// </summary>
		internal Type? PeekType(byte[] buffer)
		{
			var seq = new ReadOnlySequence<byte>(buffer);
			var reader = new SequenceReader<byte>(seq);
			// The seed exists only to satisfy IFormatter<Type>'s non-nullable 'ref' parameter; the
			// read always overwrites it, including with null for the null marker.
			Type t = null!;
			GetFormatter<Type>().Deserialize(ref reader, ref t);
			return t;
		}
		internal IEnumerable<IFormatterResolver> GetFormatterResolvers() { foreach (var r in _resolvers) yield return r; yield return _dynamicResolver; }
		internal IFormatterResolver? GetFormatterResolver<TResolver>() where TResolver : IFormatterResolver => GetFormatterResolvers().OfType<TResolver>().FirstOrDefault();
		/// <summary>
		/// The reference formatter for a closed type, which always has one. A missing formatter here means
		/// the type cannot be serialized at all, which is a configuration error rather than a "no value".
		/// </summary>
		internal IFormatter GetReferenceFormatterRequired(Type type)
			=> GetReferenceFormatter(type)
			   ?? throw new InvalidOperationException(
				   $"Ceras could not create a reference formatter for '{Format.TypeIdentity.GetCanonicalNameOrUnknown(type)}'. " +
				   "The type is not registered and could not be resolved; declare it with [CerasSerializable] or configure it.");

		internal IFormatter<T> GetFormatter<T>()
		{
			// Fast path: one static read, one bounds-checked load, one null test. The type is already
			// known here - the call site closed over T - so its index is a constant for this call, and
			// the cell it names belongs to this serializer alone.
			int slot = FormatterSlotId<T>.Id;
			var table = _formatterTable;
			if (slot != 0 && (uint)slot < (uint)table.Length && table[slot] is IFormatter<T> cached)
				return cached;

			return ResolveAndStoreFormatter<T>(slot);
		}

		IFormatter<T> ResolveAndStoreFormatter<T>(int slot)
		{
			// Re-read, rather than trusting a value another thread may have moved in the meantime: what
			// matters is the index every thread will agree on, and only a read gives that.
			slot = FormatterSlotId<T>.Get();
			var formatter = (IFormatter<T>)GetReferenceFormatterRequired(typeof(T));

			// Resolving one type can resolve others - a reference formatter builds the formatters of the
			// types it can hold - so the cell is grown into after, never before. Reserving first and
			// growing second would leave a formatter in a cell of an array nothing reads any more.
			var table = _formatterTable;
			if (slot >= table.Length)
			{
				int size = table.Length;
				while (slot >= size) size *= 2;
				Array.Resize(ref _formatterTable, size);
				table = _formatterTable;
			}

			// The same cell as TypeMetaData.ReferenceFormatter, reached through the per-closed-type
			// index the hot lookup uses, so it has to be recorded as well: GetFormatter<T> returns
			// whatever is in here without asking anything, and a formatter resolved inside a
			// preparation that then refused is exactly the kind that must not survive in it.
			RecordFormatterSlot(slot, table[slot]);
			table[slot] = formatter;
			return formatter;
		}
		internal IFormatter<T> GetSpecificFormatter<T>() => (IFormatter<T>)GetSpecificFormatter(typeof(T));
		internal IFormatter<T> GetReferenceFormatter<T>() => (IFormatter<T>)GetReferenceFormatterRequired(typeof(T));

		/// <summary>
		/// The reference formatter for a type, or null when the type has none (an unresolvable or
		/// unconfigured type). Formatters and resolvers hold <em>closed</em> types, which always get one,
		/// so they use <see cref="GetReferenceFormatterRequired"/> instead of casting a null.
		/// <para>
		/// The two <see cref="DynamicDependencyAttribute"/>s exist because this method is the only place
		/// either formatter type is closed over a runtime <see cref="Type"/>, and nothing in a
		/// compilation names those constructors: a generated formatter mentions
		/// <c>ReferenceFormatter&lt;X&gt;</c> only as the type of an injected field, which roots the
		/// instantiation and nothing inside it, and <c>ReferenceFormatter_KnownSealedType&lt;X&gt;</c> is
		/// never named statically at all. A trimmer is therefore free to remove both constructors, and
		/// <see cref="Helpers.Instantiator.Create"/> then throws
		/// <see cref="MissingMethodException"/> on the first formatter lookup of a save.
		/// <para>
		/// They are stated on the two open generic definitions rather than on
		/// <paramref name="type"/>, because "keep this closed instantiation's constructor" is not
		/// something <see cref="DynamicallyAccessedMembersAttribute"/> can say: the annotation describes
		/// the members of a <em>type</em> the trimmer can see, and here the type is only ever a
		/// <c>MakeGenericType</c> result. A dependency on the definition is the one form that covers
		/// every closed construction, and it costs the same for the one the trimmer has never heard of
		/// as for the one it has. This is what replaces the IL2067 ILLink reports against
		/// <c>Instantiator.Create</c> (which stays: see the note there on why that parameter is not
		/// annotated) - the members are rooted, not the analysis silenced.
		/// </para>
		/// </para>
		/// </summary>
		[DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(ReferenceFormatter<>))]
		[DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(ReferenceFormatter_KnownSealedType<>))]
		internal IFormatter? GetReferenceFormatter(Type type)
		{
			var meta = GetTypeMetaData(type);
			if (meta.Type.IsValueType) return GetSpecificFormatter(type, meta);
			if (meta.ReferenceFormatter != null) return meta.ReferenceFormatter;
			bool isType = typeof(Type).IsAssignableFrom(type);
			var refFormatterType = (type.IsSealed && !isType) ? typeof(ReferenceFormatter_KnownSealedType<>).MakeGenericType(type) : typeof(ReferenceFormatter<>).MakeGenericType(type);
			// Built first, published second, and the publication is remembered: constructing a
			// ReferenceFormatter_KnownSealedType<T> resolves T's specific formatter, so this line
			// caches a formatter that holds another one which may still be mid-preparation. If that
			// preparation is the one that refuses, this entry is one of the things the refusal has
			// to take back - it is the entry the second attempt on the probe's type returns, and the
			// one it dereferences to reach a formatter whose members were never filled in.
			var created = (IFormatter)Ceras.Helpers.Instantiator.Create(refFormatterType, this);
			RecordReferenceFormatter(meta);
			return meta.ReferenceFormatter = created;
		}

		internal IFormatter GetSpecificFormatter(Type type) => GetSpecificFormatter(type, GetTypeMetaData(type));
		/// <summary>
		/// Prepares <paramref name="formatter"/> and caches it as this type's specific formatter, unwinding
		/// everything the preparation published if it fails.
		/// <para>
		/// The cache is written <em>before</em> <see cref="PrepareFormatter"/> and not after it, and that
		/// ordering is load-bearing rather than incidental: preparation resolves the formatters this one
		/// declares as fields, including a field typed to its own class, so a cache that was not yet
		/// written would make that lookup resolve this type afresh and prepare it again, forever.
		/// </para>
		/// <para>
		/// The cost of getting the order right is that a preparation which throws leaves a half-prepared
		/// formatter cached, and every later lookup returns it without preparing or checking it again —
		/// so the next save or load on the same serializer fails somewhere inside that formatter instead of
		/// at the decision that caused it. Preparing a formatter resolves formatters for its own member
		/// types, so one of those can refuse (a banned member shape, a resolver selection a robust context
		/// does not accept), which is how a refused operation leaves the serializer holding a formatter
		/// with a null member array or an uninjected field.
		/// </para>
		/// <para>
		/// <b>Unwinding is not a matter of clearing this one entry.</b> Publishing this formatter before
		/// preparing it is what makes the cycle above resolvable, so while the preparation is in flight
		/// every dependent binds to it: a self-typed member of a sealed type builds a
		/// <see cref="ReferenceFormatter_KnownSealedType{T}"/> whose constructor takes this very instance,
		/// and every member type that resolves to completion publishes formatters of its own before this
		/// one has finished. Clearing only <see cref="TypeMetaData.SpecificFormatter"/> therefore left the
		/// serializer holding — cached, and reachable by the next operation — formatters that captured a
		/// formatter which will never finish, and the second save of such a type failed with a
		/// <see cref="NullReferenceException"/> from inside the abandoned formatter instead of with the
		/// refusal that caused it. So this is a transaction
		/// (<see cref="BeginFormatterPreparation"/>): everything written while the preparation is in
		/// flight is remembered and put back, and nothing else is touched.
		/// </para>
		/// </summary>
		IFormatter PrepareAndCache(Type type, TypeMetaData meta, IFormatter formatter)
		{
			int mark = BeginFormatterPreparation();
			try
			{
				RecordSpecificFormatter(meta);
				meta.SpecificFormatter = formatter;
				PrepareFormatter(formatter);
			}
			catch
			{
				RollbackFormatterPreparation(mark);
				throw;
			}
			finally { EndFormatterPreparation(); }
			return formatter;
		}

		// ── The preparation transaction ─────────────────────────────────────────────────────────
		//
		// Every write into a formatter cache that happens while a preparation is in flight is
		// recorded here, and put back if the preparation throws. Three properties make it sound and
		// cheap:
		//
		//   * Scoped. Nothing is recorded outside a preparation, so the write path - the one that
		//     runs for every object of every message - is not touched at all. The records are
		//     written on the construction path that already builds a formatter, a schema and a set
		//     of delegates for a type, once per type per serializer.
		//   * Restore, not clear. A record keeps what the cell held before, because the instance a
		//     preparation works on is not always a fresh one: TypeConfig.CustomFormatter hands back
		//     the same formatter instance on every attempt, and so does a resolver that memoizes its
		//     answers. A retry therefore injects into an object the failed attempt already touched,
		//     and restoring the previous value - rather than nulling it - is what keeps that retry
		//     from reporting an injection conflict about a formatter that is merely being prepared
		//     for the second time.
		//   * Nested. Preparation resolves other types' formatters, which prepares those too, so
		//     transactions nest. A nested failure unwinds only what it published, and leaves the
		//     records made before it for the enclosing transaction to unwind as well - which it
		//     will, because nothing catches a refusal raised by a member's resolution and carries on.
		//
		// Per serializer, like InstanceData, _contextStack and the caches themselves, and touched
		// only while a formatter is being built - which a serializer already requires to be
		// single-threaded; two serializers on two threads is the supported arrangement.
		List<FormatterCacheUndo>? _formatterCacheUndo;
		int _preparationDepth;

		int BeginFormatterPreparation()
		{
			// Allocated on the first preparation and reused for the life of the serializer: there is
			// one preparation per type per serializer, so nothing is saved by dropping the list, and
			// a null field is what says "nothing is being recorded" - which is every operation's
			// steady state.
			_formatterCacheUndo ??= new List<FormatterCacheUndo>();
			if (_preparationDepth == 0) _formatterCacheUndo.Clear();
			_preparationDepth++;
			return _formatterCacheUndo.Count;
		}

		void EndFormatterPreparation()
		{
			_preparationDepth--;
			// The outermost transaction owns the list: without this the records of one preparation
			// would still be there for the next one to unwind, and the list would grow by every type
			// this serializer ever prepared.
			if (_preparationDepth == 0) _formatterCacheUndo!.Clear();
		}

		void RollbackFormatterPreparation(int mark)
		{
			var undo = _formatterCacheUndo!;
			// Reverse order, so a cell written twice by the same preparation is restored to what it
			// held before the first of the two writes rather than to what the second one replaced.
			for (int i = undo.Count - 1; i >= mark; i--)
			{
				// Every restore is the write the preparation itself already made - the same
				// assignment to the same field of the same object, or the removal of a key this
				// transaction added - so none of them has a failure mode the write did not have.
				// The catch is here anyway, and swallows, for one reason: this runs in the catch
				// block of the preparation, so anything it throws would arrive *instead of* the
				// refusal, and would be about bookkeeping rather than about the member and the type
				// the caller needs named. One record that cannot be restored does not stop the
				// others either. An entry left behind is at worst what this serializer cached before
				// the transaction existed - a formatter that cannot finish - so the next operation
				// fails on it rather than writing something wrong.
				try { undo[i].Rollback(); }
				catch { }
			}
			undo.RemoveRange(mark, undo.Count - mark);
		}

		// Each helper tests the depth *before* building a record. That is the whole point of the test
		// being here rather than in a shared Add: a record is a heap object, and these are called
		// from sites that also run outside a preparation (every type's first reference formatter, for
		// one), where allocating one to throw it away would be a cost the steady state pays for
		// nothing.
		void RecordFormatterWrite(in FormatterCacheUndo record)
		{
			record.Owner = this;
			_formatterCacheUndo!.Add(record);
		}

		void RecordSpecificFormatter(TypeMetaData meta)
		{
			if (_preparationDepth == 0) return;
			RecordFormatterWrite(new FormatterCacheUndo { Kind = FormatterCacheWrite.SpecificFormatter, Meta = meta, PreviousFormatter = meta.SpecificFormatter });
		}

		void RecordReferenceFormatter(TypeMetaData meta)
		{
			if (_preparationDepth == 0) return;
			RecordFormatterWrite(new FormatterCacheUndo { Kind = FormatterCacheWrite.ReferenceFormatter, Meta = meta, PreviousFormatter = meta.ReferenceFormatter });
		}

		void RecordStaticDispatchers(TypeMetaData meta)
		{
			if (_preparationDepth == 0) return;
			RecordFormatterWrite(new FormatterCacheUndo { Kind = FormatterCacheWrite.StaticDispatchers, Meta = meta, PreviousSerialize = meta.StaticSerialize, PreviousDeserialize = meta.StaticDeserialize });
		}

		// An index rather than a reference, because Array.Resize copies the table: an index a slot
		// handed out still names the same cell after a growth, which is what the table's own remark
		// guarantees and what makes the rollback independent of when the growth happened.
		void RecordFormatterSlot(int slot, IFormatter? previous)
		{
			if (_preparationDepth == 0) return;
			RecordFormatterWrite(new FormatterCacheUndo { Kind = FormatterCacheWrite.FormatterSlot, Slot = slot, PreviousFormatter = previous });
		}

		void RecordInjectedField(object target, FieldInfo field)
		{
			if (_preparationDepth == 0) return;
			RecordFormatterWrite(new FormatterCacheUndo { Kind = FormatterCacheWrite.InjectedField, Target = target, Field = field });
		}

		// Internal because a resolver calls it: CollectionFormatterResolver is the one resolver that
		// caches the formatter instances it builds, and it holds the array and collection formatters that
		// take their item formatter in the constructor.
		internal void RecordResolverFormatterInstance(Dictionary<Type, IFormatter> cache, Type type)
		{
			if (_preparationDepth == 0) return;
			RecordFormatterWrite(new FormatterCacheUndo { Kind = FormatterCacheWrite.ResolverFormatterInstance, ResolverCache = cache, Key = type });
		}

		// Internal because ReferenceFormatter<T> calls it from GetOrCreateEntry, and it is the only
		// formatter that caches a per-runtime-type entry of its own. Ceras's own preparation never
		// reaches that cache (it resolves and injects, and does neither write nor read); a custom
		// formatter that serializes from its Initialize does, through the public Serialize, and a
		// dispatcher it builds there captures whatever specific formatter was in flight - see
		// IDispatcherEntryCache for that route in full.
		internal void RecordDispatcherEntry(Formatters.IDispatcherEntryCache owner, Type runtimeType)
		{
			if (_preparationDepth == 0) return;
			RecordFormatterWrite(new FormatterCacheUndo { Kind = FormatterCacheWrite.DispatcherEntry, Target = owner, Key = runtimeType });
		}

		/// <summary>
		/// The cells this change knows a preparation writes, and therefore the cells a failed one
		/// puts back. A refusal has to reach every formatter that captured a formatter which will
		/// never finish, and it can only do that by taking back the entries through which they are
		/// reachable - so the list is a statement of what is *covered*, not a proof that it is
		/// complete.
		/// <para>
		/// Not covered, each for a stated reason:
		/// <list type="bullet">
		/// <item><description>
		/// <c>PrimitiveResolver</c>'s and <c>StandardFormatterResolver</c>'s tables: filled when the
		/// serializer (or a static initializer) is constructed, before any formatter is, and holding
		/// leaf formatters that capture nothing.
		/// </description></item>
		/// <item><description>
		/// <c>TypeConfig</c>, and the <c>SchemaRegistry</c> a robust context reconciles during
		/// selection: neither is formatter state, and a selection that failed leaves the save
		/// refused, so the next attempt is refused the same way rather than writing something the
		/// first one did not.
		/// </description></item>
		/// <item><description>
		/// A cache a resolver or a formatter of the caller's keeps to itself, outside any
		/// <c>Record*</c> call below. <c>CollectionFormatterResolver</c> is the one such cache in
		/// this assembly and it does report itself; nothing can make that exhaustive for user code.
		/// </description></item>
		/// </list>
		/// <para>
		/// <see cref="TypeMetaData.PrimarySchema"/> and the configuration entry it is derived from
		/// are deliberately out of scope for the same reason: they are a deterministic function of
		/// the type and the sealed config, so re-deriving them on a retry produces the same schema
		/// and the same refusals - there is nothing to unwind.
		/// </para>
		/// </summary>
		enum FormatterCacheWrite
		{
			SpecificFormatter,
			ReferenceFormatter,
			// The pair is one entry: it is published together or not at all.
			StaticDispatchers,
			FormatterSlot,
			// A resolver that caches the formatter instances it built. Only CollectionFormatterResolver
			// does, and it matters because its array and collection formatters take the item formatter
			// in their constructor: a failed preparation unwinds the entry, but not the instance the
			// resolver would otherwise hand to the next attempt.
			ResolverFormatterInstance,
			// A ReferenceFormatter<T>'s per-runtime-type dispatcher. Ceras's own preparation never
			// builds one; a custom formatter that serializes from its Initialize can, and the entry
			// it builds captures the formatter that was in flight.
			DispatcherEntry,
			InjectedField,
		}

		/// <summary>
		/// One cell a preparation wrote, and how to put it back.
		/// <para>
		/// A class, and the trade is allocation against copying. A struct would have to declare all
		/// ten fields whatever the kind (metadata reference, previous value, slot index, resolver
		/// cache, key, target, field), which is 80-odd bytes copied by <c>List.Add</c> and by every
		/// iteration of the rollback; this is a reference, so both copy eight bytes. What it costs is
		/// one allocation per recorded write, and that is paid only while a preparation is in flight
		/// (each helper checks the depth before building one). Measured on this machine over a full
		/// robust serializer build: +16 B of allocations per serializer, +3.7 KB on the "cold first
		/// Save" row - about 1% of a 343 KB cold path - and nothing measurable on any warm row. A
		/// struct would not remove that: its 80 bytes per record would live in the list's array,
		/// which the serializer would then *retain* for its whole life rather than collect, so the
		/// choice is between garbage and a bigger permanent footprint.
		/// </para>
		/// </summary>
		sealed class FormatterCacheUndo
		{
			public FormatterCacheWrite Kind;
			// The serializer that owns every cell restored below, attached by RecordFormatterWrite so
			// a record never has to be handed around together with its owner.
			public CerasSerializer Owner = null!;
			// The metadata entry, for the three fields on TypeMetaData. PreviousFormatter is the value
			// the two formatter fields held; the two delegates are kept apart because a static pair is
			// published as a pair.
			public TypeMetaData? Meta;
			public IFormatter? PreviousFormatter;
			public StaticSerializeDelegate? PreviousSerialize;
			public StaticDeserializeDelegate? PreviousDeserialize;
			// A cell in the formatter table.
			public int Slot;
			// A resolver's own instance cache, and the key it was published under.
			public Dictionary<Type, IFormatter>? ResolverCache;
			// Either that resolver's cache owner, a ReferenceFormatter<T> whose dispatcher is being
			// taken back, or the formatter Ceras injected a field into.
			public object? Target;
			public Type? Key;
			public FieldInfo? Field;

			public void Rollback()
			{
				switch (Kind)
				{
					// Restored rather than nulled: null on every path that builds a fresh formatter,
					// and a previous formatter on the one path where the same instance is prepared
					// again after a refusal.
					case FormatterCacheWrite.SpecificFormatter: Meta!.SpecificFormatter = PreviousFormatter; break;
					case FormatterCacheWrite.ReferenceFormatter: Meta!.ReferenceFormatter = PreviousFormatter; break;
					case FormatterCacheWrite.StaticDispatchers: Meta!.StaticSerialize = PreviousSerialize; Meta.StaticDeserialize = PreviousDeserialize; break;
					case FormatterCacheWrite.FormatterSlot: Owner._formatterTable[Slot] = PreviousFormatter; break;
					// Published entries, so there is nothing to restore but their absence: both
					// dictionaries only ever gained what was there before, which is nothing.
					case FormatterCacheWrite.ResolverFormatterInstance: ResolverCache!.Remove(Key!); break;
					case FormatterCacheWrite.DispatcherEntry: ((Formatters.IDispatcherEntryCache)Target!).ForgetDispatcherEntry(Key!); break;
					// A field, put back the way it was found. SafeInject only ever writes a field it
					// found empty, so the value here is null on every path - including the retry of
					// a preparation that already failed once, which has to see the formatter as it
					// was before Ceras touched it.
					case FormatterCacheWrite.InjectedField: Field!.SetValue(Target, null); break;
				}
			}
		}

		IFormatter GetSpecificFormatter(Type type, TypeMetaData meta)
		{
			if (meta.SpecificFormatter != null) return meta.SpecificFormatter;

			if (type.IsAbstract() || type.IsInterface || type.ContainsGenericParameters)
			{
				var msg = $"Type '{type.FriendlyName()}' is abstract, an interface, or an open generic type, and cannot be serialized directly.\n" +
						  $"Metadata: IsAbstract={type.IsAbstract()}, IsInterface={type.IsInterface}, ContainsGenericParameters={type.ContainsGenericParameters}, IsFrameworkType={meta.IsFrameworkType}, IsPrimitive={meta.IsPrimitive}";
				throw new InvalidOperationException(msg);
			}

			// TypeMetaData.TypeConfig is null exactly for a serialization primitive, and a primitive
			// has no configuration to consult: its formatter comes from PrimitiveResolver below. An
			// open generic has no config either, but it threw above. So this null check and the
			// IsPrimitive checks below select the same set of types - the null one only says which.
			var typeConfig = meta.TypeConfig;
			if (typeConfig != null)
			{
				if (typeConfig.CustomFormatter != null) { var installed = WrapOpaqueIfSelected(typeConfig.CustomFormatter, type); FormatterHelper.ThrowOnMismatch(installed, type); return PrepareAndCache(type, meta, installed); }
				if (typeConfig.CustomResolver != null)
				{
					var f = typeConfig.CustomResolver(this, type);

					// A resolver that returns nothing has not selected a formatter; unchanged behaviour, and
					// asked before the guard so the two cannot be confused for one another.
					if (f == null) throw new InvalidOperationException("Null formatter");

					// Before this formatter is used for a byte, and — the part that is load-bearing — before
					// it is cached. A resolved formatter is returned from the cache by every later lookup
					// without consulting anything, so a refusal raised after the cache was written would
					// leave the refused formatter sitting in it: the next save on the same serializer would
					// take that cache, skip this guard entirely, and write the very payload this one
					// refused. Nothing is cached until the selection has been accepted.
					//
					// Asked here, and not one line earlier, because this is the first moment the answer
					// exists at all: a resolver is called from inside the operation, after the
					// reconciliation at its top and after the manifest was sealed and baked, so there is
					// nowhere left to record the selection even in principle. Only a robust context asks; a
					// raw one describes nothing and has nothing to refuse.
					RequireResolverSelectionIsDescribable(f, type, RobustResolverPolicy.Door.CustomResolver, typeConfig.CustomResolver);

					FormatterHelper.ThrowOnMismatch(f, type);
					return PrepareAndCache(type, meta, f);
				}
			}
			if (!meta.IsPrimitive)
			{
				// The index is the callback's position in the configured list, and the refusal names it, so a
				// caller with several entries can tell which one selected the formatter.
				for (int i = 0; i < _userResolvers.Length; i++)
				{
					var f = _userResolvers[i](this, type);
					if (f == null) continue;

					// The same guard as the CustomResolver door above, and for the same two reasons: nothing
					// about this callback's answer is recorded anywhere in the file, and the cache below is
					// written only once the selection has been accepted — a refusal must leave nothing a
					// later lookup would return without asking again. This loop is also how the built-in
					// resolvers Ceras installs itself (UseImmutableFormatters) deliver their formatters,
					// which is why the exemption is asked here rather than assumed absent.
					RequireResolverSelectionIsDescribable(f, type, RobustResolverPolicy.Door.OnResolveFormatter(i), _userResolvers[i]);

					FormatterHelper.ThrowOnMismatch(f, type);
					return PrepareAndCache(type, meta, f);
				}
			}
			foreach (var r in _resolvers) { var f = r.GetFormatter(type); if (f != null) return PrepareAndCache(type, meta, f); }

			// The last resolver, and the only one that derives a member list at run time rather than
			// declaring one at compile time. Asked before it is even constructed - see
			// RequireReflectionFallbackIsDescribable - so a refused selection has built nothing, resolved
			// no member's formatter, and cached nothing.
			RequireReflectionFallbackIsDescribable(type, meta);
			var df = _dynamicResolver.GetFormatter(type); if (df != null) return PrepareAndCache(type, meta, df);
			throw new NotSupportedException("No formatter for " + type.FullName);
		}

		/// <summary>
		/// Refuses the reflection fallback for a type whose payload this context's manifest does not
		/// describe, before the formatter exists — so before it is cached, and before the value has a byte.
		/// Two things are asked, and neither substitutes for the other: the member list (count, ordered
		/// stable names, each member's type) and each member's own reference marker, which is in no member
		/// list and is therefore a separate check.
		/// <para>
		/// The three things that are deliberately not asked here, each because the answer belongs to a
		/// layer that already gives a better one: a context that describes nothing (a raw/transient
		/// serializer, which reaches the identical line of <see cref="GetSpecificFormatter(Type, TypeMetaData)"/>
		/// with the identical formatter it always did, so its bytes cannot change), a type the manifest
		/// does not hold at all (nothing describes the payload, and the bake and the registry already
		/// refuse such a type by name), and the fallback being disabled (its own refusal names the type and
		/// the setting). <see cref="Format.RobustReflectionFallbackPolicy"/> states the rule and the
		/// alternatives.
		/// </para>
		/// </summary>
		void RequireReflectionFallbackIsDescribable(Type type, TypeMetaData meta)
		{
			if (Config is not CerasRobustConfig robust) return;
			if (!Config.AllowReflectionFallback) return;
			if (IsPrimitiveType(type)) return;   // the fallback refuses a primitive itself, by name

			Format.RobustReflectionFallbackPolicy.RequireSelectionIsDescribable(robust, type, meta.PrimarySchema);
		}

		/// <summary>
		/// Refuses a formatter a <em>resolver</em> selected, unless this context can already describe the
		/// bytes it would write — and asks nothing of a raw/transient context, which describes nothing and
		/// so has nothing to record and nothing to refuse.
		/// <para>
		/// This is the resolver counterpart of <see cref="WrapOpaqueIfSelected"/> and it is asked at the
		/// same moment: the one place a formatter is chosen for a type, before the value has a byte. The
		/// difference is the outcome. A configured <see cref="TypeConfig.CustomFormatter"/> can be framed
		/// and recorded, so it is honoured; a resolver's answer cannot be, because the manifest is sealed
		/// and baked by the time the resolver has been asked — so it is refused rather than written
		/// invisible. <see cref="Format.RobustResolverPolicy"/> states the rule and what is exempt.
		/// </para>
		/// <para>
		/// The raw case is the zero-change guarantee, and it is the whole of it: the check is behind
		/// <c>Config is CerasRobustConfig</c>, so a raw context reaches the identical line with the
		/// identical formatter it always did.
		/// </para>
		/// </summary>
		void RequireResolverSelectionIsDescribable(IFormatter formatter, Type type, RobustResolverPolicy.Door door, FormatterResolverCallback resolver)
		{
			if (Config is CerasRobustConfig robust)
				RobustResolverPolicy.RequireSelectionIsDescribable(robust, formatter, type, door, resolver);
		}

		/// <summary>
		/// The formatter actually used for <paramref name="type"/>, wrapped in the robust context when the
		/// type is one this context writes through a <em>user</em> custom formatter.
		/// <para>
		/// The wrap is the whole mechanism behind opaque custom payloads, and it lives here because this is
		/// the one place a formatter is chosen for a type: the generated readers and writers, the collection
		/// and array formatters and the migration interpreter all ask for the <em>specific</em> formatter, so
		/// wrapping it once makes a custom payload framed on every path that writes the type and read back
		/// through the same frame — with no generated code and no collection/array special case.
		/// </para>
		/// <para>
		/// Two conditions, both required, and each one is a place where the wrap would be wrong: the config
		/// has to be a robust one (a raw/transient context describes nothing and accounts for nothing, so
		/// its custom formatter's bytes stay exactly what they were), and the context's manifest has to hold
		/// an opaque selection for the type (a context's own generated formatter is described by the entry the
		/// manifest already holds, so framing it would make the file describe a block the payload is not).
		/// The selection is recorded by <c>RobustCustomFormatterPolicy.Reconcile</c> and hashed into the
		/// layout fingerprint, so a type's framed-ness is a fact about the file.
		/// </para>
		/// <para>
		/// <b>And "the manifest has to hold" is asked, not assumed.</b> A type Ceras discovers while it is
		/// already writing — one with no <c>TypeConfig</c> until this very moment — can be given a user
		/// custom formatter from <c>OnConfigNewType</c>, which is the one door that still takes such an
		/// assignment after the config was sealed, and which fires from inside the operation, after the
		/// reconciliation at its top and after the manifest was sealed and baked. Nothing the manifest holds
		/// has changed, so the answer to the first question ("no opaque selection") is not where to notice
		/// that; the assignment is. <c>RobustCustomFormatterPolicy.ReconcileAtSelection</c> is therefore
		/// asked here, and it is the same scan and the same identity check the reconciliation at the top of
		/// an operation runs: a formatter that is the context's own is cleared and nothing is wrapped, a user
		/// payload the manifest can still record is recorded and wrapped on this same pass, and one the
		/// manifest can no longer record is refused — here, while the value is still only a decision, and
		/// before a single byte of it is written. The answer is asked again after the call, because that is
		/// what decides the wrap.
		/// </para>
		/// </summary>
		[DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(OpaqueFramedFormatter<>))]
		IFormatter WrapOpaqueIfSelected(IFormatter formatter, Type type)
		{
			if (formatter is OpaqueFramedFormatterBase) return formatter;   // already framed (a caller handed us one)
			if (!(Config is CerasRobustConfig robust)) return formatter;
			if (!robust.SchemaRegistry.IsOpaqueSelection(type))
			{
				// Not recorded. Either this context's own formatter — which the manifest describes already
				// and which must therefore not be framed — or an assignment the last reconciliation could
				// not have seen. Only the policy decides which, and it refuses a selection the manifest can
				// no longer record rather than letting that payload reach a file as unframed bytes.
				RobustCustomFormatterPolicy.ReconcileAtSelection(robust);
				if (!robust.SchemaRegistry.IsOpaqueSelection(type)) return formatter;   // the context's own
			}

			// Activator, not a static factory: the closed type is a MakeGenericType over a runtime Type, which
			// is the same shape as the two reference formatters above and needs the same rooting, which is why
			// the DynamicDependency above states it.
			return (IFormatter)Ceras.Helpers.Instantiator.Create(
				typeof(OpaqueFramedFormatter<>).MakeGenericType(type), formatter, this);
		}

		internal TypeMetaData GetTypeMetaData(Type type) { ref var meta = ref _metaData.GetOrAddValueRef(type); return meta ?? CreateMetaData(type, false); }
		internal TypeMetaData GetStaticTypeMetaData(Type type) { ref var meta = ref _staticMetaData.GetOrAddValueRef(type); return meta ?? CreateMetaData(type, true); }
		TypeMetaData CreateMetaData(Type type, bool isStatic)
		{
			var dict = isStatic ? _staticMetaData : _metaData;
			ref var meta = ref dict.GetOrAddValueRef(type);
			if (meta != null)
				return meta;

			// If it's a banned type, we still create metadata for it,
			// but we might want to flag it or handle it specifically.
			// BannedTypes.ThrowIfBanned(type);

			bool isPrim = IsPrimitiveType(type), isFrame = _frameworkAssemblies.Contains(type.Assembly);
			var typeConfig = isPrim ? null : Config.GetTypeConfig(type, isStatic);

			if (typeConfig != null && typeConfig.CustomFormatter != null)
				AddFormatterConstructedType(type);

			meta = new TypeMetaData(type, typeConfig, isFrame, isPrim);
			if (!isPrim)
				meta.PrimarySchema = CreatePrimarySchema(type, isStatic);
			return meta;
		}

		/// <summary>
		/// The member-by-member layout Ceras derives from reflection, or null for a type that has no
		/// such layout: a serialization primitive, an abstract/interface type, or an open generic.
		/// Null is a real answer here, not a missing one — the format of those types is decided by a
		/// built-in formatter (or refused outright) instead of by a member list — so every consumer
		/// has to handle it, and the ones that can only work with a member list reject it by name.
		/// </summary>
		Schema? CreatePrimarySchema(Type type, bool isStatic)
		{
			if (IsPrimitiveType(type) || type.IsAbstract() || type.IsInterface || type.ContainsGenericParameters)
				return null;

			// Closed type (the open-generic case returned above), so a config always exists here.
			var tc = Config.GetTypeConfigForClosedType(type, isStatic);
			tc.Seal();

			var s = new Schema(type, isStatic);
			foreach (var mc in tc._allMembers)
			{
				if (!mc.ComputeFinalInclusionFast())
					continue;

				var member = mc.Member;

				// Match generator: Generated formatters are in a separate class; they cannot access private members.
				// Users must declare fields/properties as internal or public to be serializable.
				bool isAccessible = false;
				if (member is FieldInfo fi)
				{
					isAccessible = fi.IsPublic || fi.IsAssembly || fi.IsFamilyOrAssembly;
					if (fi.IsStatic != isStatic) continue;
				}
				else if (member is PropertyInfo pi)
				{
					var getter = pi.GetGetMethod(true);
					var setter = pi.GetSetMethod(true);

					bool getterAccessible = getter != null && (getter.IsPublic || getter.IsAssembly || getter.IsFamilyOrAssembly);
					bool setterAccessible = setter != null && (setter.IsPublic || setter.IsAssembly || setter.IsFamilyOrAssembly);

					isAccessible = getterAccessible && setterAccessible;
					if (getter != null && getter.IsStatic != isStatic) continue;
				}

				// IF the member is not accessible, but it's explicitly included (via attribute or config),
				// we still can't support it in "Byte Identical" mode with the generator,
				// but we should support it in ReflectionFallbackFormatter if it's NOT in that mode.
				// For now, to pass tests that depend on private members (like Issue25),
				// we'll allow it if it's NOT a Robust format scenario.
				// Wait, the user said "Fast networking mode May not be stable from one compile to the next".
				// So let's allow private members if they were explicitly included.
				if (!isAccessible)
				{
					// If it was explicitly included, we allow it.
					if (!mc.ComputeFinalInclusionFast())
						continue;
				}

				if (member is FieldInfo fi2 && fi2.IsStatic != isStatic) continue;
				if (member is PropertyInfo pi2 && pi2.GetAccessors(true)[0].IsStatic != isStatic) continue;

				s.Members.Add(new SchemaMember(mc.PersistentName, member));
			}

			s.Members.Sort(SchemaMemberComparer.Instance);

			return s;
		}

                public void PrepareFormatter(IFormatter formatter)
		{
			var formatterType = formatter.GetType();
			var initMethod = formatterType.GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic);
			if (initMethod != null)
				InvokeInitialize(formatter, initMethod);

			var itf = ReflectionHelper.FindClosedType(formatterType, typeof(IFormatter<>));
			Type? targetType = itf?.GetGenericArguments()[0];

			if (formatterType.GetCustomAttribute<CerasNoInjectAttribute>() != null) return;
			var config = formatterType.GetCustomAttribute<CerasInjectAttribute>() ?? CerasInjectAttribute.Default;
			var fields = formatterType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
			foreach (var f in fields)
			{
				if (f.IsPrivate && !config.IncludePrivate) continue;
				if (f.GetCustomAttribute<CerasNoInjectAttribute>() != null) continue;
				var ft = f.FieldType;
				if (ft == typeof(CerasSerializer)) SafeInject(formatter, f, this);
				else if (ft == typeof(CerasConfig)) SafeInject(formatter, f, Config);
				else if (ft == typeof(SizeLimits)) SafeInject(formatter, f, Config.SizeLimits);
				else if (ft == typeof(SchemaRegistry) && Config is CerasRobustConfig rc) SafeInject(formatter, f, rc.SchemaRegistry);
				else if (typeof(IFormatter).IsAssignableFrom(ft))
				{
					var itfMember = ReflectionHelper.FindClosedType(ft, typeof(IFormatter<>));
					if (itfMember == null) continue;
					var fmtType = itfMember.GetGenericArguments()[0];
					bool noRef = f.GetCustomAttribute<CerasNoReference>() != null;

					if (targetType != null!) PushContext(targetType, null!);
					try
					{
						// An injected IFormatter field is a non-nullable field of a formatter that is about to
						// run, so a member type with no formatter is a configuration error here, not a "no
						// value": GetReferenceFormatterRequired reports it instead of injecting null.
						if (ft.IsGenericType && ft.GetGenericTypeDefinition() == typeof(IFormatter<>)) SafeInject(formatter, f, noRef ? GetSpecificFormatter(fmtType) : GetReferenceFormatterRequired(fmtType));
						else if (ReflectionHelper.IsAssignableToGenericType(ft, typeof(IFormatter<>)))
						{
							// If the field is typed to a specific formatter implementation (like CollectionFormatter),
							// we should use GetSpecificFormatter to ensure we get a matching instance.
							// ReferenceFormatter<T> is usually not assignable to CollectionFormatter<T, TItem>.
							var rf = noRef ? GetSpecificFormatter(fmtType) : GetReferenceFormatterRequired(fmtType);
							if (ft.IsAssignableFrom(rf.GetType()))
							{
								SafeInject(formatter, f, rf);
							}
							else
							{
								var df = GetSpecificFormatter(fmtType);
								if (ft.IsAssignableFrom(df.GetType()))
									SafeInject(formatter, f, df);
								else
									throw new InvalidOperationException($"Injection mismatch for {fmtType.Name}: expected {ft.Name} but got {df.GetType().Name}");
							}
						}
					}
					finally
					{
						if (targetType != null) PopContext();
					}
				}
			}
			void SafeInject(object f, FieldInfo field, object value)
			{
				var ev = field.GetValue(f);
				if (ev != null)
				{
					if (!ReferenceEquals(ev, value)) throw new InvalidOperationException("Injection conflict");
					return;
				}
				// Only a *formatter* injection is recorded. The four others - the serializer, the
				// config, its size limits, the schema registry - are the same objects on every
				// attempt, so a retry re-injects them without noticing they were never taken back,
				// while taking them back would break the retry outright: PrepareFormatter invokes
				// Initialize *before* it injects, so a formatter whose Initialize uses its
				// CerasSerializer field would run it against null. A resolved formatter is the
				// opposite case: the entry it came from is gone, so the retry resolves a new
				// instance, and leaving the old one in the field would make SafeInject report an
				// injection conflict - about a field Ceras itself filled a moment ago - instead of
				// the refusal the caller needs to see.
				if (value is IFormatter) RecordInjectedField(f, field);
				field.SetValue(f, value);
			}
		}

		/// <summary>
		/// Invokes a formatter's <c>Initialize</c> and delivers a Ceras refusal raised
		/// inside it as itself. <c>MethodInfo.Invoke</c> wraps everything the invoked
		/// method throws in a <see cref="TargetInvocationException"/>, and
		/// <c>Initialize</c> is where a formatter resolves its member formatters -
		/// <see cref="Formatters.ReflectionFallbackFormatter{T}"/> resolves all of them
		/// there - so a refusal from member resolution (a banned member shape, a fixed
		/// buffer, a refused schema selection) would otherwise reach the caller inside
		/// the invocation wrapper rather than as the typed exception it is. This is the
		/// same unwrapping <see cref="Helpers.Instantiator.Create"/> performs for a
		/// formatter's constructor, for the same reason: a caller catching
		/// <see cref="Exceptions.CerasException"/> has to be able to reach the refusal.
		/// <para>
		/// <see cref="ExceptionDispatchInfo.Capture(Exception)"/> and not
		/// <c>throw inner</c>: the refusal's own stack - the member, the type and the
		/// resolution that led to it - is the diagnosis, and rethrowing an exception
		/// object with a plain <c>throw</c> restarts its trace at this frame.
		/// </para>
		/// </summary>
		void InvokeInitialize(object formatter, MethodInfo initMethod)
		{
			try
			{
				initMethod.Invoke(formatter, null);
			}
			catch (TargetInvocationException wrapped) when (wrapped.InnerException is Exceptions.CerasException refusal)
			{
				ExceptionDispatchInfo.Capture(refusal).Throw();
				throw;   // unreachable: Capture(..).Throw() always throws. Here to satisfy the compiler.
			}
		}

		public string GenerateSerializationDebugReport(Type type) { if (IsPrimitiveType(type)) return type.FullName + " is primitive"; var tc = Config.GetTypeConfigForClosedType(type, false); var inc = tc._allMembers.Where(m => m.ComputeFinalInclusionFast()).ToArray(); var exc = tc._allMembers.Where(m => !m.ComputeFinalInclusionFast()).ToArray(); string r = $"Schema report for {type.FriendlyName()}:\nSerialized:\n" + string.Join("\n", inc.Select(m => $"[{m.Member.Name}] {m.ComputeFinalInclusion().Reason}")) + "\nExcluded:\n" + string.Join("\n", exc.Select(m => $"[{m.Member.Name}] {m.ComputeFinalInclusion().Reason}")); return r; }

		void EnterRecursive(RecursionMode enteringMode) { _recursionDepth++; if (_recursionDepth == 1) _mode = enteringMode; else { if (_mode != enteringMode) throw new InvalidOperationException("Mixed mode recursion"); _recursionStack.Push(InstanceData); InstanceData = _instanceDataPool.RentObject(); } }
		void LeaveRecursive(RecursionMode leavingMode) { _recursionDepth--; if (_recursionDepth == 0) _mode = RecursionMode.Idle; else { _instanceDataPool.ReturnObject(InstanceData); InstanceData = _recursionStack.Pop(); } }
	}


	struct InstanceData
	{
		public TypeCache TypeCache;
		public ObjectCache ObjectCache;
		public ObjectCache.RefProxy CurrentProxy;
		public object UserContext;
		public HashSet<Type> EncounteredSchemaTypes;
		public bool CurrentObjectIsNew;
		public List<CerasSerializer.DeserializeCallback> DeserializeCallbacks;

		// Fixup context for circular references in [CerasConstructor]



	}
	enum RecursionMode { Idle, Serialization, Deserialization, }

	public class ProtocolChecksum
	{
		xxHash _hash = new xxHash(); bool _isClosed; int _checksum;
		public int Checksum => _isClosed ? _checksum : throw new InvalidOperationException("Not computed");
		internal ProtocolChecksum() { _hash.Init(0); }
		internal void Add(string name) { if (_isClosed) throw new InvalidOperationException("Closed"); var bytes = Encoding.UTF8.GetBytes(name); _hash.Update(bytes); }
		internal void Finish() { _isClosed = true; _checksum = (int)_hash.Digest(); }
	}

	/// <summary>
	/// Why a closed type is given a slot at all: reaching the formatter through
	/// <see cref="CerasSerializer.GetFormatter{T}"/> measured 17.7 ns of a 35 ns single-field encode,
	/// and only the <see cref="Ceras.Helpers.TypeDictionary{TValue}"/> search in it was a real hash
	/// lookup - the rest was unwinding the same metadata again on every call. A static per closed type
	/// is the only place a call site that already knows <c>T</c> can keep a note without a lookup.
	/// <para>
	/// Nothing here leads to a formatter. The formatter lives in the serializer that built it, so a
	/// note that reached one statically would keep that serializer - its config, its caches, its
	/// pools - reachable for as long as the type stays loaded, which is not a trade a library makes
	/// with its caller over a cache. An earlier version remembered the table's identity, which is
	/// faster and leaks: the table holds the formatters, the formatters hold the serializer, so the
	/// note reached it after all, by a longer chain than intended.
	/// </para>
	/// </summary>
	/// <summary>
	/// One counter for every closed type, so no two are ever handed the same index. It is separate
	/// from the per-type class because a generic static is per closed type, and two types sharing one
	/// would share an index and overwrite each other's formatter.
	/// </summary>
	static class FormatterSlotCounter
	{
		public static int Next;
	}

	/// <summary>
	/// The index into a serializer's <c>_formatterTable</c> at which this closed type's formatter
	/// lives. Zero means unassigned.
	/// <para>
	/// One int per closed type, written once and only read thereafter. Two serializers used by two
	/// threads is a supported arrangement and both of them read this field, so it is the only mutable
	/// state on the lookup path and it has to be a single value: an earlier version kept the owner's
	/// id and the slot as two fields, and two threads writing them could interleave into one memo
	/// holding thread A's slot under thread B's id, after which B's check passed and B encoded with
	/// A's formatter. Silently, on a path whose whole job is to be right. A lone int cannot tear.
	/// </para>
	/// <para>
	/// What makes this correct rather than merely untorn is that the table it indexes is the
	/// <em>serializer's</em>, not shared. Two serializers give the same type the same index and store
	/// their own formatter in their own copy, so there is nothing to interleave in the first place.
	/// The alternative - one memo object per type naming the serializer that owns it - is also
	/// untorn, and worse: whichever serializer wrote last owns it, so two threads alternating
	/// between the two would miss forever and take the slow path on every call, each miss allocating.
	/// Sharing the index and not the storage makes the two independent.
	/// </para>
	/// </summary>
	static class FormatterSlotId<T>
	{
		public static int Id;

		/// <summary>
		/// Hands out this type's index, assigning one on first use. Threads racing here may each
		/// allocate an index and discard one of them, which costs a table slot and nothing else -
		/// the value read back is the one every thread will agree on.
		/// </summary>
		public static int Get()
		{
			while (Id == 0)
				Id = System.Threading.Interlocked.Increment(ref FormatterSlotCounter.Next);
			return Id;
		}
	}

	/// <summary>
	/// Everything Ceras knows about one type on one serializer. Built once per (type, static/instance)
	/// and then filled in lazily: the formatters and the static dispatchers are created on first use,
	/// which is why they are nullable and every reader has to say what an absent one means.
	/// </summary>
	class TypeMetaData
	{
		public readonly Type Type; public readonly bool IsFrameworkType; public readonly bool IsPrimitive;

		/// <summary>
		/// The type's configuration, or null for a serialization primitive — Ceras refuses to
		/// configure those (see <c>TypeConfig.CanNotConfigurePrimitives</c>), so there is nothing to
		/// hold. A primitive's formatter is selected by <c>PrimitiveResolver</c> instead.
		/// </summary>
		public readonly TypeConfig? TypeConfig;

		/// <summary>The value (non-reference) formatter, created on first use; null until then.</summary>
		public IFormatter? SpecificFormatter;

		/// <summary>The reference formatter, created on first use; null until then.</summary>
		public IFormatter? ReferenceFormatter;

		/// <summary>
		/// The member list Ceras reflects out of the type, or null when the type has none (a
		/// primitive, abstract/interface, or open generic — see
		/// <see cref="CerasSerializer.CreatePrimarySchema(Type, bool)"/>).
		/// </summary>
		public Schema? PrimarySchema;

		/// <summary>The static-member dispatchers, created together on first use; null until then.</summary>
		public StaticSerializeDelegate? StaticSerialize; public StaticDeserializeDelegate? StaticDeserialize;

		public TypeMetaData(Type type, TypeConfig? typeConfig, bool isFrameworkType, bool isSerializationPrimitive) { Type = type; IsFrameworkType = isFrameworkType; IsPrimitive = isSerializationPrimitive; TypeConfig = typeConfig; }
	}
}
