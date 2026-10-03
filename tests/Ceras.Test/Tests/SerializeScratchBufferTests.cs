using System;
using System.Buffers;
using System.Reflection;
using Ceras.Formatters;
using Xunit;

namespace Ceras.Test
{
    /// <summary>
    /// The per-thread scratch buffer behind <c>Serialize&lt;T&gt;(T)</c>: the
    /// convenience overload writes into an array this thread keeps, so it pays
    /// for neither a pool rental nor the rental's bookkeeping per message, and
    /// the result is still copied out of it.
    /// <para>
    /// Three things can go wrong with such a buffer, and each has a test: a
    /// nested call must not write over the buffer the outer call is still
    /// filling (the scratch leaves the thread's slot while it is in use and a
    /// nested call rents from the pool instead); a message that outgrows the
    /// scratch must still be written correctly without leaving a pool rental
    /// outstanding (the growth path replaces a caller-owned buffer with a
    /// rental, and that rental is handed straight back); and a one-off huge
    /// message must not pin a huge buffer on its thread (only a
    /// default-sized scratch is ever kept).
    /// </para>
    /// </summary>
    public class SerializeScratchBufferTests
    {
        [CerasSerializable]
        public struct Inner
        {
            public int A;
            public int B;
        }

        // A struct, so its slot's formatter is the specific formatter itself
        // and no reference marker is written in front of the formatter's own
        // bytes - the test can then read its markers back at a known offset.
        [CerasSerializable]
        public struct Outer
        {
            public int Head;
            public Inner Nested;
            public int Tail;
        }

        [CerasSerializable]
        public class Big
        {
            public byte[] Data = Array.Empty<byte>();
        }

        const int HeadMarker = unchecked((int)0xF0F1F2F3);
        const int TailMarker = unchecked((int)0xE0E1E2E3);

        /// <summary>
        /// A formatter that re-enters the convenience overload from inside its
        /// own Serialize - the shape a callback that saves, or a formatter that
        /// embeds another value, produces - and then keeps writing into the
        /// outer call's buffer.
        /// </summary>
        class NestedSerializeFormatter : IFormatter<Outer>
        {
            readonly CerasSerializer _ser;

            public NestedSerializeFormatter(CerasSerializer ser) => _ser = ser;

            public void Serialize(IBufferWriter<byte> writer, Outer value)
            {
                SerializerBinary.WriteInt32Fixed(writer, HeadMarker);

                // The re-entrant call: the convenience overload, on this thread,
                // while the outer call's buffer is still being filled.
                var nested = _ser.Serialize(value.Nested);

                SerializerBinary.WriteInt32Fixed(writer, nested.Length);
                writer.Write(nested);

                SerializerBinary.WriteInt32Fixed(writer, TailMarker);
            }

            public void Deserialize(ref SequenceReader<byte> reader, ref Outer value)
                => throw new NotSupportedException("The test reads the bytes it is handed instead.");

            public void SerializeUntyped(IBufferWriter<byte> writer, object value) => Serialize(writer, (Outer)value);
            public void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member)
                => throw new NotSupportedException();
        }

        /// <summary>
        /// The decisive case for re-entrancy. The outer call writes its head
        /// marker, re-enters the convenience overload, and writes its tail
        /// marker; all of it must land contiguously in the outer call's own
        /// buffer. A scratch that stayed in the thread's slot through the
        /// nested call would have that call write the nested message over the
        /// outer call's first bytes - the head marker would come back as the
        /// nested message's first field.
        /// </summary>
        [Fact]
        public void ANestedSerializeFromACallback_DoesNotDisturbTheOuterWrite()
        {
            var ceras = new CerasFastSerializer(c => c.ConfigType<Outer>().CustomResolver = (s, t) => new NestedSerializeFormatter(s));

            var value = new Outer { Head = 1, Nested = new Inner { A = 2, B = 3 }, Tail = 4 };

            int liveBefore = CerasBufferPool.LiveRentals;
            var outerBytes = ceras.Serialize(value);

            // Head marker first, tail marker last, and the nested message in
            // between, complete: the nested call returned exactly the bytes a
            // standalone convenience call returns.
            Assert.Equal(HeadMarker, FixedInt32At(outerBytes, 0));
            int nestedLength = FixedInt32At(outerBytes, 4);
            Assert.True(nestedLength > 0);
            var nestedBytes = outerBytes.AsSpan(8, nestedLength).ToArray();
            Assert.Equal(nestedBytes, ceras.Serialize(new Inner { A = 2, B = 3 }));

            var nested = ceras.Deserialize<Inner>(nestedBytes);
            Assert.Equal(2, nested.A);
            Assert.Equal(3, nested.B);

            Assert.Equal(TailMarker, FixedInt32At(outerBytes, outerBytes.Length - 4));
            Assert.Equal(8 + nestedLength + 4, outerBytes.Length);

            // The nested call rented and returned its own buffer, so the pool
            // is exactly as it was.
            Assert.Equal(liveBefore, CerasBufferPool.LiveRentals);

            // And the thread's scratch is back in its slot, not left
            // outstanding by the outer call.
            Assert.NotNull(ScratchOfThread());
            Assert.False(ScratchOutstanding());
        }

        /// <summary>
        /// The same re-entrancy, repeated: a reused scratch that leaked state
        /// from a nested call would show up on the second call.
        /// </summary>
        [Fact]
        public void ANestedSerializeFromACallback_KeepsWorkingAcrossCalls()
        {
            var ceras = new CerasFastSerializer(c => c.ConfigType<Outer>().CustomResolver = (s, t) => new NestedSerializeFormatter(s));

            for (int i = 0; i < 8; i++)
            {
                var outerBytes = ceras.Serialize(new Outer { Head = 1, Nested = new Inner { A = 2, B = 3 }, Tail = 4 });

                Assert.Equal(HeadMarker, FixedInt32At(outerBytes, 0));
                int nestedLength = FixedInt32At(outerBytes, 4);
                Assert.Equal(TailMarker, FixedInt32At(outerBytes, 8 + nestedLength));
            }
        }

        /// <summary>
        /// The scratch path writes the same bytes the pooled path writes for
        /// the same value: the buffer an operation writes into is not part of
        /// the format.
        /// </summary>
        [Fact]
        public void TheScratchPath_WritesTheSameBytesAsThePooledPath()
        {
            var ceras = new CerasFastSerializer();
            var value = new Big { Data = new byte[128] };

            var viaScratch = ceras.Serialize(value);

            byte[] pooled = CerasBufferPool.Rent(4096);
            try
            {
                int offset = 0;
                int written = ceras.Serialize(value, ref pooled, ref offset);
                var viaPool = pooled.AsSpan(0, written).ToArray();

                Assert.Equal(viaPool, viaScratch);
            }
            finally { CerasBufferPool.Return(pooled); }
        }

        /// <summary>
        /// A message bigger than the scratch grows it. Growth replaces the
        /// caller-owned scratch with the pool rental the growth path hands
        /// out for a caller-owned buffer, so that rental is returned here -
        /// the pool's outstanding-rental count is unchanged - and the
        /// thread's scratch is dropped rather than kept grown: the next
        /// message starts from a fresh default-sized one.
        /// </summary>
        [Fact]
        public void AGrownScratch_WritesCorrectly_AndLeavesThePoolBalanced()
        {
            var ceras = new CerasFastSerializer();
            var value = new Big { Data = new byte[6000] };

            int liveBefore = CerasBufferPool.LiveRentals;
            var first = ceras.Serialize(value);
            var second = ceras.Serialize(value);

            // Correct: both messages are complete and equal, and both decode.
            Assert.Equal(first, second);
            var decoded = ceras.Deserialize<Big>(first);
            Assert.Equal(6000, decoded.Data.Length);

            // The growth rented and returned, so nothing is outstanding.
            Assert.Equal(liveBefore, CerasBufferPool.LiveRentals);

            // The grown scratch was not kept. The next message starts a
            // fresh default-sized one.
            Assert.Null(ScratchOfThread());
            var small = ceras.Serialize(new Inner { A = 1, B = 2 });
            var scratch = ScratchOfThread();
            Assert.NotNull(scratch);
            Assert.Equal(CerasSerializer.DefaultBufferSize, scratch!.Length);
        }

        /// <summary>
        /// A one-off huge message grows the scratch many times over. Every
        /// grown array is a rental the growth path handed out, and every one
        /// is returned, so the thread pins nothing bigger than the
        /// default-sized scratch it keeps - a huge message must not leave a
        /// huge buffer behind for the rest of the session. The next message
        /// starts a fresh default-sized scratch.
        /// </summary>
        [Fact]
        public void AnOversizedMessage_DropsTheScratch_AndTheNextMessageStartsFresh()
        {
            var ceras = new CerasFastSerializer();
            var huge = new Big { Data = new byte[70_000] };

            int liveBefore = CerasBufferPool.LiveRentals;
            var bytes = ceras.Serialize(huge);

            // Correct despite the growth past the cap.
            var decoded = ceras.Deserialize<Big>(bytes);
            Assert.Equal(70_000, decoded.Data.Length);
            Assert.Equal(liveBefore, CerasBufferPool.LiveRentals);

            // The oversized scratch was dropped, not kept.
            Assert.Null(ScratchOfThread());
            Assert.False(ScratchOutstanding());

            // The next message starts a fresh default-sized scratch and works.
            var small = ceras.Serialize(new Inner { A = 1, B = 2 });
            var scratch = ScratchOfThread();
            Assert.NotNull(scratch);
            Assert.Equal(CerasSerializer.DefaultBufferSize, scratch!.Length);
        }

        /// <summary>
        /// The pool rental the convenience overload used to pay for on
        /// every message: while the write is in progress, no pool
        /// rental is outstanding, because the working buffer is this
        /// thread's own scratch and not a rental. A nested convenience
        /// call - the one the sampling formatter below makes - does
        /// rent, for the duration of the nested write only.
        /// <para>
        /// This is the one thing about the scratch that a caller can
        /// observe from the outside, and it is what the overload's
        /// documentation now claims: neither a rental nor its
        /// bookkeeping is paid per message.
        /// </para>
        /// </summary>
        [Fact]
        public void TheConvenienceOverload_HoldsNoPoolRentalWhileWriting()
        {
            int sampled = -1;
            var ceras = new CerasFastSerializer(c => c.ConfigType<Sampled>().CustomResolver
                = (s, t) => new SamplingFormatter(s, () => sampled = CerasBufferPool.LiveRentals));

            int liveBefore = CerasBufferPool.LiveRentals;
            var bytes = ceras.Serialize(new Sampled());

            // The write itself held no rental. (The nested convenience
            // call the formatter made is over by the time it was
            // sampled, so it does not show up either.)
            Assert.Equal(liveBefore, sampled);
            Assert.True(bytes.Length > 0);
            Assert.Equal(liveBefore, CerasBufferPool.LiveRentals);
        }

        [CerasSerializable]
        public class Sampled
        {
            public int Value;
        }

        /// <summary>
        /// Samples the pool's outstanding-rental count from inside the
        /// write, and re-enters the convenience overload to prove the
        /// nested call is what rents, not the outer one.
        /// </summary>
        class SamplingFormatter : IFormatter<Sampled>
        {
            readonly CerasSerializer _ser;
            readonly Action _sample;

            public SamplingFormatter(CerasSerializer ser, Action sample) { _ser = ser; _sample = sample; }

            public void Serialize(IBufferWriter<byte> writer, Sampled value)
            {
                // The nested call rents for its own duration and returns
                // it before the sample below runs.
                var nested = _ser.Serialize(new Inner { A = 1, B = 2 });
                SerializerBinary.WriteInt32(writer, nested.Length);
                _sample();
            }

            public void Deserialize(ref SequenceReader<byte> reader, ref Sampled value)
                => throw new NotSupportedException();

            public void SerializeUntyped(IBufferWriter<byte> writer, object value) => Serialize(writer, (Sampled)value);
            public void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member)
                => throw new NotSupportedException();
        }

        /// <summary>A fixed-width int32 the test's own format wrote, read
        /// back the way the formatter wrote it.</summary>
        static int FixedInt32At(byte[] bytes, int offset)
            => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));

        /// <summary>The thread's scratch, read white-box: the cap and the
        /// slot-return are thread-static state no API exposes.</summary>
        static byte[]? ScratchOfThread()
            => (byte[]?)typeof(CerasSerializer)
                .GetField("_scratchBuffer", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null);

        static bool ScratchOutstanding()
            => (bool)typeof(CerasSerializer)
                .GetField("_scratchOutstanding", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
    }
}
