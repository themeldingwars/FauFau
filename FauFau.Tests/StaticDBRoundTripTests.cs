using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using FauFau.Formats;
using FauFau.Util;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shouldly;
using static FauFau.Formats.StaticDB;

namespace FauFau.Tests
{
    [TestClass]
    public class StaticDBRoundTripTests
    {
        private static StaticDB Create(params Table[] tables) => new StaticDB
        {
            Patch = "test-1962",
            Flags = HeaderFlags.ObfuscatedPool | HeaderFlags.Compressed | HeaderFlags.Client,
            Tables = new List<Table>(tables),
        };

        private static Table Table(string name, Column[] columns, params object[][] rows)
        {
            Table table = new Table { Id = Checksum.FFnv32(name), Columns = new List<Column>(columns), NullableColumn = new List<Column>(), Rows = new List<Row>() };
            foreach (object[] fields in rows)
            {
                Row row = new Row();
                row.Fields.AddRange(fields);
                table.Rows.Add(row);
            }
            return table;
        }

        private static Column Col(string name, DBType type) => new Column { Id = Checksum.FFnv32(name), Type = type };

        private static byte[] Inflate(byte[] file)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(8));
            byte[] payload = file.AsSpan(128, (int)size).ToArray();
            MersenneTwister.Xor(Checksum.FFnv32("test-1962"), payload);
            byte[] data = new byte[BinaryPrimitives.ReadInt32LittleEndian(payload)];
            using DeflateStream z = new DeflateStream(new MemoryStream(payload, 10, payload.Length - 10), CompressionMode.Decompress);
            z.ReadAtLeast(data, data.Length, false);
            return data;
        }

        private static uint Key(byte[] inflated, int tableIndex, int row, int fieldStart)
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(inflated.AsSpan(4));
            int fields = 0;
            for (int i = 0; i < count; i++)
                fields += BinaryPrimitives.ReadUInt16LittleEndian(inflated.AsSpan(6 + i * 11 + 6));
            int rowInfo = 6 + count * 11 + fields * 8 + tableIndex * 8;
            int offset = BinaryPrimitives.ReadInt32LittleEndian(inflated.AsSpan(rowInfo));
            int rowSize = BinaryPrimitives.ReadUInt16LittleEndian(inflated.AsSpan(6 + tableIndex * 11 + 4));
            return BinaryPrimitives.ReadUInt32LittleEndian(inflated.AsSpan(offset + row * rowSize + fieldStart));
        }

        [TestMethod]
        public void Write_EmptyList_KeepsAnEntry()
        {
            StaticDB sdb = Create(Table("dbtest::Lists", [Col("id", DBType.UInt), Col("points", DBType.Vector2Array)],
                [1U, new List<FauFau.Util.CommmonDataTypes.Vector2>()],
                [2U, null]));
            sdb.Write(out byte[] bytes);
            StaticDB read = new StaticDB();
            read.Read(bytes);
            read.Tables[0].Rows[0][1].ShouldBeOfType<List<FauFau.Util.CommmonDataTypes.Vector2>>().ShouldBeEmpty();
            read.Tables[0].Rows[1][1].ShouldBeNull();
        }

        [TestMethod]
        public void Write_EmptyListAndEmptyString_ShareOneEntry()
        {
            StaticDB sdb = Create(Table("dbtest::Mixed", [Col("id", DBType.UInt), Col("name", DBType.String), Col("ids", DBType.UIntArray)],
                [1U, "", new List<uint>()]));
            sdb.Write(out byte[] bytes);
            byte[] inflated = Inflate(bytes);
            Key(inflated, 0, 0, 4).ShouldBe(Key(inflated, 0, 0, 8));
        }

        [TestMethod]
        public void Write_SmallEntries_UseShortKeys()
        {
            StaticDB sdb = Create(Table("dbtest::Strings", [Col("id", DBType.UInt), Col("name", DBType.String)],
                [1U, "short"],
                [2U, new string('x', 300)]));
            sdb.Write(out byte[] bytes);
            byte[] inflated = Inflate(bytes);
            uint shortKey = Key(inflated, 0, 0, 4);
            uint longKey = Key(inflated, 0, 1, 4);
            (shortKey & 1).ShouldBe(0u);
            (shortKey >> 24).ShouldBe(6u);
            (longKey & 1).ShouldBe(1u);
        }

        [TestMethod]
        public void Write_PoolEntries_AreInRowOrder()
        {
            StaticDB sdb = Create(Table("dbtest::Order", [Col("a", DBType.String), Col("b", DBType.String)],
                ["a0", "b0"],
                ["a1", "b1"]));
            sdb.Write(out byte[] bytes);
            byte[] inflated = Inflate(bytes);
            uint a0 = Key(inflated, 0, 0, 0), b0 = Key(inflated, 0, 0, 4), a1 = Key(inflated, 0, 1, 0);
            ((b0 >> 1) & 0x7FFFFF).ShouldBeGreaterThan((a0 >> 1) & 0x7FFFFF);
            ((a1 >> 1) & 0x7FFFFF).ShouldBeGreaterThan((b0 >> 1) & 0x7FFFFF);
        }

        [TestMethod]
        public void Write_ZlibStream_EndsWithAdler32()
        {
            StaticDB sdb = Create(Table("dbtest::Thing", [Col("id", DBType.UInt)], [1U], [2U]));
            sdb.Write(out byte[] bytes);
            byte[] inflated = Inflate(bytes);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8));
            byte[] payload = bytes.AsSpan(128, (int)size).ToArray();
            MersenneTwister.Xor(Checksum.FFnv32("test-1962"), payload);
            using MemoryStream ms = new MemoryStream();
            using (ZLibStream z = new ZLibStream(new MemoryStream(payload, 8, payload.Length - 8), CompressionMode.Decompress))
                z.CopyTo(ms);
            ms.ToArray().ShouldBe(inflated);
        }

        [TestMethod]
        public void Write_Tables_StartOn128BytesAndPoolFollowsLastTable()
        {
            StaticDB sdb = Create(
                Table("dbtest::A", [Col("id", DBType.UInt)], [1U], [2U], [3U]),
                Table("dbtest::B", [Col("id", DBType.UInt)]),
                Table("dbtest::C", [Col("id", DBType.UInt), Col("name", DBType.String)], [1U, "x"]));
            sdb.Write(out byte[] bytes);
            byte[] inflated = Inflate(bytes);
            int count = BinaryPrimitives.ReadUInt16LittleEndian(inflated.AsSpan(4));
            int rowInfo = 6 + count * 11 + 4 * 8;
            for (int i = 0; i < count; i++)
                (BinaryPrimitives.ReadInt32LittleEndian(inflated.AsSpan(rowInfo + i * 8)) % 128).ShouldBe(0);
            int lastOffset = BinaryPrimitives.ReadInt32LittleEndian(inflated.AsSpan(rowInfo + 2 * 8));
            int pool = BinaryPrimitives.ReadInt32LittleEndian(inflated.AsSpan(rowInfo + count * 8));
            pool.ShouldBe(lastOffset + 8);
        }

        [TestMethod]
        public void WriteRead_RealClientDbs_AreByteIdentical()
        {
            string dir = Environment.GetEnvironmentVariable("FAUFAU_SDB_DIR");
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                Assert.Inconclusive("Set FAUFAU_SDB_DIR to a folder of client .sd2 files");

            foreach (string path in Directory.GetFiles(dir, "*.sd2"))
            {
                byte[] original = File.ReadAllBytes(path);
                StaticDB sdb = new StaticDB();
                sdb.Read(original);
                sdb.Write(out byte[] written);
                written.ShouldBe(original, path);
            }
        }
    }
}
