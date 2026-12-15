// SPDX-License-Identifier: MIT
using System.IO;
using System.Text;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace GaussianSplatting.Runtime
{
    static class SPZFileReader
    {
        public struct Header
        {
            public int version, count, degree, fractionalBits;
            public int streamCount;
            public uint tocOffset;

            public int dataSize => checked(count * ((version == 1 ? 6 : 9) + 7 + (version < 3 ? 3 : 4) + ((degree + 1) * (degree + 1) - 1) * 3));
        }

        public static Header ReadHeader(Stream stream)
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, true);
            if (r.ReadUInt32() != 0x5053474e) throw new InvalidDataException("Invalid SPZ magic");
            uint version = r.ReadUInt32();
            if (version < 1 || version > 4) throw new InvalidDataException($"SPZ version {version} is not supported (supported: 1–4)");
            int count = checked((int)r.ReadUInt32());
            int degree = r.ReadByte(), fractional = r.ReadByte();
            int flags = r.ReadByte(), streamCount = r.ReadByte();
            if (fractional > 24) throw new InvalidDataException("Invalid SPZ fractional bits");
            const int antialiasedFlag = 0x1, extensionsFlag = 0x2;
            if ((flags & ~(antialiasedFlag | extensionsFlag)) != 0)
                throw new InvalidDataException($"Unsupported SPZ flags: 0x{flags:X2} (known: 0x01 antialiased, 0x02 extensions)");
            if ((flags & antialiasedFlag) != 0)
                UnityEngine.Debug.LogWarning("This SPZ was trained with antialiasing; rendering will not be fully correct");
            uint tocOffset = 0;
            if (version == 4)
            {
                tocOffset = r.ReadUInt32();
                for (int i = 0; i < 3; ++i)
                    if (r.ReadUInt32() != 0) throw new InvalidDataException("Nonzero SPZ reserved header bytes");
                // note: SH stream is omitted for degree zero
                if (streamCount != (degree == 0 ? 5 : 6)) throw new InvalidDataException("Invalid SPZ stream count");
                if (tocOffset < FixedHeaderSize || tocOffset > stream.Length - streamCount * 16)
                    throw new InvalidDataException("Invalid SPZ table offset");
                // ReadStreams seeks to tocOffset itself, so leaving the stream inside/after the extension zone is fine
                if ((flags & extensionsFlag) != 0)
                    ReadExtensions(r, tocOffset);
            }
            else if ((flags & extensionsFlag) != 0)
            {
                // legacy gzip files store extension records after the splat data; they are not parsed here,
                // and the stream is left right after the header as the legacy decompressor expects
                UnityEngine.Debug.LogWarning("This SPZ has extensions, which are ignored for SPZ versions 1–3; if they change the stored coordinate system the result will be misoriented");
            }
            return new Header { version = (int)version, count = count, degree = degree, fractionalBits = fractional, streamCount = streamCount, tocOffset = tocOffset };
        }

        const int FixedHeaderSize = 32;

        // SPZ extension type IDs are (vendorId << 16) | extensionId
        const uint ExtSafeOrbitCameraAdobe = 0xADBE0002;
        const uint ExtCoordinateSystemAdobe = 0xADBE0003;

        // values of the SPZ CoordinateSystem enum (nianticlabs/spz src/cc/splat-types.h) that matter here
        const uint CoordinateSystemUnspecified = 0, CoordinateSystemRUB = 4, CoordinateSystemMax = 16;

        // v4 extension records occupy plaintext bytes [32, tocOffset) as back-to-back
        // [u32 type][u32 byteLength][byteLength payload bytes], little-endian.
        // Unknown records are skipped; malformed or truncated records are rejected before the TOC is parsed.
        static void ReadExtensions(BinaryReader r, uint tocOffset)
        {
            var stream = r.BaseStream;
            stream.Position = FixedHeaderSize;
            long end = tocOffset;
            while (stream.Position < end)
            {
                long remaining = end - stream.Position;
                if (remaining < 8)
                    throw new InvalidDataException($"Truncated SPZ extension record header at byte {stream.Position}");
                uint type = r.ReadUInt32();
                uint length = r.ReadUInt32();
                if (length > remaining - 8)
                    throw new InvalidDataException($"SPZ extension 0x{type:X8} payload ({length} bytes) extends past the table of contents");
                long next = stream.Position + length;
                switch (type)
                {
                    case ExtCoordinateSystemAdobe:
                        if (length != 4)
                            throw new InvalidDataException($"Invalid SPZ_ADOBE_coordinate_system payload size {length} (expected 4)");
                        CheckCoordinateSystem(r.ReadUInt32());
                        break;
                    case ExtSafeOrbitCameraAdobe:
                        // viewer camera limits only; does not affect splat data
                        break;
                    default:
                        UnityEngine.Debug.LogWarning($"Unknown SPZ extension type 0x{type:X8} ({length} bytes) was skipped; loaded data may be incorrect");
                        break;
                }
                stream.Position = next;
            }
        }

        // SPZ_ADOBE_coordinate_system labels the coordinate system the packed data is already stored in.
        // The loader assumes the SPZ default (RUB) and does not implement other conversions, so anything
        // else is rejected rather than loaded misoriented.
        static void CheckCoordinateSystem(uint system)
        {
            if (system == CoordinateSystemUnspecified)
            {
                UnityEngine.Debug.LogWarning("SPZ_ADOBE_coordinate_system is UNSPECIFIED (0); assuming the SPZ default RUB");
                return;
            }
            if (system > CoordinateSystemMax)
                throw new InvalidDataException($"Invalid SPZ coordinate system value {system} (valid: 1–16)");
            if (system != CoordinateSystemRUB)
                throw new InvalidDataException($"Unsupported SPZ coordinate system {system} (SPZ_ADOBE_coordinate_system); only the default RUB (4) is supported");
        }

        public struct StreamInfo
        {
            public int inputOffset, inputSize, outputOffset, outputSize;
            public ZstdDecoder.Error error;
        }

        // read the v4 TOC, leaving the stream at the start of the compressed attribute data
        public static NativeArray<StreamInfo> ReadStreams(Stream source, Header header)
        {
            source.Position = header.tocOffset;
            using var reader = new BinaryReader(source, Encoding.UTF8, true);
            var streams = new NativeArray<StreamInfo>(header.streamCount, Allocator.Persistent);
            try
            {
                int inputOffset = 0, outputOffset = 0;
                for (int i = 0; i < streams.Length; ++i)
                {
                    int inputSize = checked((int)reader.ReadUInt64());
                    ulong outputSize = reader.ReadUInt64();
                    int bytesPerSplat = i switch { 0 => 9, 1 => 1, 2 => 3, 3 => 3, 4 => 4, _ => ((header.degree + 1) * (header.degree + 1) - 1) * 3 };
                    int expectedSize = checked(header.count * bytesPerSplat);
                    if (inputSize == 0 || outputSize != (ulong)expectedSize) throw new InvalidDataException("Invalid SPZ stream size");
                    streams[i] = new StreamInfo { inputOffset = inputOffset, inputSize = inputSize, outputOffset = outputOffset, outputSize = expectedSize };
                    inputOffset = checked(inputOffset + inputSize);
                    outputOffset = checked(outputOffset + expectedSize);
                }
                if (inputOffset != source.Length - source.Position) throw new InvalidDataException("SPZ compressed data size mismatch");
                return streams;
            }
            catch { streams.Dispose(); throw; }
        }

        // each v4 attribute is an independent zstd stream.
        // decode directly into the same  layout used by v3, with separate scratch space per stream
        [BurstCompile(CompileSynchronously = true)]
        public struct DecompressJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<byte> input;
            [NativeDisableParallelForRestriction] public NativeArray<byte> output, scratch;
            public NativeArray<StreamInfo> streams;

            public void Execute(int index)
            {
                var stream = streams[index];
                stream.error = ZstdDecoder.Decompress(input.GetSubArray(stream.inputOffset, stream.inputSize),
                    output.GetSubArray(stream.outputOffset, stream.outputSize),
                    scratch.GetSubArray(index * ZstdDecoder.ScratchSize, ZstdDecoder.ScratchSize), out int written);
                if (stream.error == ZstdDecoder.Error.None && written != stream.outputSize)
                    stream.error = ZstdDecoder.Error.InvalidData;
                streams[index] = stream;
            }
        }
    }
}
