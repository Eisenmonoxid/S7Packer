using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace S7Packer.Source
{
	internal class BBAArchiveFile
    {
		private const uint PROD_HEAD_DELTA = 1231853475;
		private const int PROD_HEAD_LOOP = 7;
		private const uint PROD_FILE_DELTA = 1532281822;
		private const int PROD_FILE_LOOP = 8;
		private const uint DEMO_HEAD_DELTA = 1131190179;
		private const int DEMO_HEAD_LOOP = 6;
		private const uint DEMO_FILE_DELTA = 1532019678;
		private const int DEMO_FILE_LOOP = 9;
		// ------------------------------------------------------------ \\
		private readonly bool IS_PRODUCT;
		private readonly bool USE_CONCURRENT_PROCESSING;
		private readonly bool DISCARD_EXTRACTED_FILES;
		// ------------------------------------------------------------ \\
		private readonly string ArchiveOutputDirectoryPath;
		private readonly FileStream ArchiveFileStream;
		private readonly string ArchiveFileName;
		private readonly SafeFileHandle ArchiveFileHandle;
		private readonly List<BBADataEntry> GlobalFileData;
		private readonly CompressionLevel GlobalLevel;

		public BBAArchiveFile(FileStream Archive, bool IsProductVersion, bool UseConcurrentProcessing = true, bool DiscardExtractedFiles = false)
		{
			ArchiveFileStream = Archive;
			ArchiveFileName = Archive.Name;
			ArchiveFileHandle = Archive.SafeFileHandle;
			IS_PRODUCT = IsProductVersion;
			USE_CONCURRENT_PROCESSING = UseConcurrentProcessing;
			DISCARD_EXTRACTED_FILES = DiscardExtractedFiles;

			FileInfo Info = new(ArchiveFileName);
			ArchiveOutputDirectoryPath = Path.Combine(Info.DirectoryName, Path.GetFileNameWithoutExtension(Info.Name) + "_Extracted");

			using BinaryReader Reader = new(ArchiveFileStream, Encoding.UTF8, true);
			ArchiveFileStream.Seek(0, SeekOrigin.Begin);
			
			BBAHeader Header = new(Reader.ReadBytes((int)BBAHeader.Size));
			BBADirectoryHeader DirectoryHeader = ParseBBADirectoryHeader(Reader, Header);
			(BBADirectory Directory, ReadOnlySpan<byte> Data) = ParseBBADirectoryAndFileDictionary(Reader, DirectoryHeader);
			BBADirectoryDefinition DirectoryDefinition = Directory.GetDefinition();
			GlobalFileData = ParseBBADataEntries(Data[(int)(DirectoryDefinition.OffsetFileEntries + 4)..], DirectoryDefinition.NumberOfFiles);
			BBAFileHashTable HashTable = ParseHashTable(Data[(int)DirectoryDefinition.OffsetFileHashtable..]);

			Console.WriteLine("\n[INFO] Loaded BBA archive with " + GlobalFileData.Count + " files and " + HashTable.TotalSize + " HashTable entries.");
		}

		public BBAArchiveFile(string OutputArchiveFilePath, bool IsProductVersion, CompressionLevel? Level, bool UseConcurrentProcessing = true)
		{
			IS_PRODUCT = IsProductVersion;
			USE_CONCURRENT_PROCESSING = UseConcurrentProcessing;
			ArchiveFileName = OutputArchiveFilePath;
			GlobalLevel = Level ?? CompressionLevel.SmallestSize;

			ArchiveFileStream = File.OpenWrite(OutputArchiveFilePath);
		}

		public void CreateArchiveFileByFolder(string InputFolderPath)
		{
			if (!ArchiveFileStream.CanWrite)
			{
				Console.WriteLine("[ERROR] Could write to archive file: " + ArchiveFileName);
				return;
			}

			uint Delta = IS_PRODUCT ? PROD_FILE_DELTA : DEMO_FILE_DELTA;
			int LoopCount = IS_PRODUCT ? PROD_FILE_LOOP : DEMO_FILE_LOOP;

			DataEntryCreator Creator = new(Delta, LoopCount, IS_PRODUCT, GlobalLevel);
			(List<BBADataEntry> PackedFiles, ChunkedDataStream TemporaryFileData) =
				Creator.GatherFileDataEntries(InputFolderPath, USE_CONCURRENT_PROCESSING);

			WriteFullBBAArchiveFile(PackedFiles, TemporaryFileData);
		}

		public bool ExtractAllFilesFromArchive()
		{
			uint Delta = IS_PRODUCT ? PROD_FILE_DELTA : DEMO_FILE_DELTA;
            int LoopCount = IS_PRODUCT ? PROD_FILE_LOOP : DEMO_FILE_LOOP;

			List<BBADataEntry> FilesToExtract = [];
			foreach (BBADataEntry Element in GlobalFileData)
			{
				if (Element.FileName != ".")
				{
					FilesToExtract.Add(Element);
				}
			}

			int MaxDegreeOfParallelism = USE_CONCURRENT_PROCESSING ? Math.Max(1, Environment.ProcessorCount) : 1;
			bool[] ExtractionResults = new bool[FilesToExtract.Count];
			void ExtractElement(int Index)
			{
				ExtractionResults[Index] = ExtractFileFromArchive(FilesToExtract[Index], Delta, LoopCount);
			}

			if (USE_CONCURRENT_PROCESSING && FilesToExtract.Count > 1)
			{
				Parallel.For(0, FilesToExtract.Count, new ParallelOptions
				{
					MaxDegreeOfParallelism = MaxDegreeOfParallelism
				}, ExtractElement);
			}
			else
			{
				for (int i = 0; i < FilesToExtract.Count; i++)
				{
					ExtractElement(i);
				}
			}

			bool Result = true;
			foreach (bool ExtractionResult in ExtractionResults)
			{
				Result &= ExtractionResult;
			}

			Console.WriteLine("\n[INFO] All files extracted to: " + ArchiveOutputDirectoryPath);
			return Result;
		}

		private bool ExtractFileFromArchive(BBADataEntry CurrentFile, uint Delta, int LoopCount)
		{
			ref BBADataEntryDefinition Definition = ref CurrentFile.GetDefinition();

			string OutputPath = Path.Combine(ArchiveOutputDirectoryPath, CurrentFile.FileName).Replace('\\', Path.DirectorySeparatorChar);
			if (Definition.FileType == (uint)BBAArchiveDataEntryType.Directory)
			{
				if (!DISCARD_EXTRACTED_FILES)
				{
					Directory.CreateDirectory(OutputPath);
				}

				return true;
			}

			string OutputDirectory = Path.GetDirectoryName(OutputPath);
			if (!DISCARD_EXTRACTED_FILES)
			{
				Directory.CreateDirectory(OutputDirectory);
			}

			long StoredSize = Definition.FileType == (uint)BBAArchiveDataEntryType.TEA
				? ((long)Definition.CompressedFileSize + 3) & ~3L
				: Definition.CompressedFileSize;
			if (Definition.FileType == (uint)BBAArchiveDataEntryType.TEA)
			{
				Console.WriteLine("[TEA] Name: " + CurrentFile.FileName);
				return ExtractTEAFile(CurrentFile, OutputPath, StoredSize, Delta, LoopCount);
			}

			Stream WriteStream;
            try
			{
				WriteStream = DISCARD_EXTRACTED_FILES
					? Stream.Null
					: new FileStream(OutputPath, FileMode.Create, FileAccess.Write, FileShare.None);
			}
			catch (Exception ex)
			{
				Console.WriteLine("[ERROR] Could not open file for writing: " + OutputPath + "\n" + ex.Message);
				return false;
			}

			using ArchiveRangeStream Source = new(ArchiveFileHandle, Definition.FileOffset, StoredSize);
			using (WriteStream)
			{
				switch (Definition.FileType)
				{
					case (uint)BBAArchiveDataEntryType.Compressed:
					{
						Console.WriteLine("[GZIP] Name: " + CurrentFile.FileName);
						using CompressedChunkDecryptingStream DecryptedSource = new(
							Source,
							Definition.FileNameLength,
							IS_PRODUCT);
						using GZipStream GZip = new(DecryptedSource, CompressionMode.Decompress);
						GZip.CopyTo(WriteStream);
						break;
					}
					default:
					{
						Console.WriteLine("[DEFAULT] Name: " + CurrentFile.FileName);
						Source.CopyTo(WriteStream);
						break;
					}
				}
			}

			if (!DISCARD_EXTRACTED_FILES)
			{
				SetOutputTimestamp(OutputPath, Definition.TimeStamp);
			}

			return true;
		}

		private bool ExtractTEAFile(BBADataEntry CurrentFile, string OutputPath, long StoredSize, uint Delta, int LoopCount)
		{
			ref BBADataEntryDefinition Definition = ref CurrentFile.GetDefinition();
			uint FileOffset = Definition.FileOffset;
			uint FileNameLength = Definition.FileNameLength;
			uint BlockSize = Definition.BlockSize;
			long DecompressedSize = Definition.DecompressedFileSize;
			if (BlockSize == 0)
			{
				throw new InvalidDataException("TEA archive entry has a zero block size: " + CurrentFile.FileName);
			}

			int BlockCount = checked((int)((StoredSize + BlockSize - 1) / BlockSize));
			FileStream Output = null;
			try
			{
				if (!DISCARD_EXTRACTED_FILES)
				{
					Output = new FileStream(OutputPath, FileMode.Create, FileAccess.Write, FileShare.None);
					Output.SetLength(Definition.DecompressedFileSize);
				}
			}
			catch (Exception ex)
			{
				Output?.Dispose();
				Console.WriteLine("[ERROR] Could not open file for writing: " + OutputPath + "\n" + ex.Message);
				return false;
			}

			void DecryptBlock(int Index)
			{
				long BlockOffset = Index * BlockSize;
				int BlockLength = (int)Math.Min(BlockSize, StoredSize - BlockOffset);
				byte[] Block = new byte[BlockLength];
				Utility.ReadArchiveData(ArchiveFileHandle, Block.AsSpan(), FileOffset + BlockOffset);
				Crypt.HandleTEAFile(Block, FileNameLength, BlockSize, Delta, LoopCount, false, false);

				int BytesToWrite = (int)Math.Min(BlockLength, Math.Max(0, DecompressedSize - BlockOffset));
				if (Output != null && BytesToWrite > 0)
				{
					RandomAccess.Write(Output.SafeFileHandle, Block.AsSpan(0, BytesToWrite), BlockOffset);
				}
			}

			try
			{
				if (USE_CONCURRENT_PROCESSING && BlockCount > 1)
				{
					Parallel.For(0, BlockCount, DecryptBlock);
				}
				else
				{
					for (int i = 0; i < BlockCount; i++)
					{
						DecryptBlock(i);
					}
				}
			}
			finally
			{
				Output?.Dispose();
			}

			if (!DISCARD_EXTRACTED_FILES)
			{
				SetOutputTimestamp(OutputPath, Definition.TimeStamp);
			}

			return true;
		}

		private static void SetOutputTimestamp(string OutputPath, ulong TimeStamp)
		{
			new FileInfo(OutputPath)
			{
				LastWriteTime = TimeStamp == 0
					? DateTime.Now
					: BBADataEntry.GetDateTimeFromTimeStamp(TimeStamp)
			};
		}

		private static List<BBADataEntry> ParseBBADataEntries(ReadOnlySpan<byte> Data, UInt32 AmountOfFiles)
		{
			List<BBADataEntry> Result = [with((int)AmountOfFiles)];

			int DataIndex = 0;
			for (uint i = 0; i < AmountOfFiles; i++)
			{
				BBADataEntry Entry = new(Data[DataIndex..]);
				Result.Add(Entry);
				DataIndex += Entry.GetFullSizeWithPadding();
			}

			return Result;
		}

		private (BBADirectory, byte[]) ParseBBADirectoryAndFileDictionary(BinaryReader Reader, BBADirectoryHeader DirectoryHeader)
		{
            uint Delta = IS_PRODUCT ? PROD_FILE_DELTA : DEMO_FILE_DELTA;
            int LoopCount = IS_PRODUCT ? PROD_FILE_LOOP : DEMO_FILE_LOOP;

			BBADirectoryHeaderDefinition HeaderDefinition = DirectoryHeader.GetDefinition();
            Reader.BaseStream.Position = HeaderDefinition.OffsetLow;
            byte[] Bytes = Reader.ReadBytes((int)HeaderDefinition.Length);
            Crypt.Decrypt(Bytes, BBADirectory.Keys, Delta, LoopCount);

			return (new BBADirectory(Bytes), Bytes);
		}

        private BBADirectoryHeader ParseBBADirectoryHeader(BinaryReader Reader, BBAHeader Header)
        {
			uint Delta = IS_PRODUCT ? PROD_HEAD_DELTA : DEMO_HEAD_DELTA;
            int LoopCount = IS_PRODUCT ? PROD_HEAD_LOOP : DEMO_HEAD_LOOP;

			byte[] Bytes = Reader.ReadBytes((int)Header.GetDefinition().Size);
			Crypt.Decrypt(Bytes, BBADirectoryHeader.Keys, Delta, LoopCount);

			return new BBADirectoryHeader(Bytes);
        }

		private static BBAFileHashTable ParseHashTable(ReadOnlySpan<byte> Data)
		{
			Int32 Offset = sizeof(UInt32);
			UInt32 AmountOfHashTableEntries = MemoryMarshal.Read<UInt32>(Data[..Offset]);
			BBAFileHashTable HashTable = new(AmountOfHashTableEntries);
			return HashTable.ParseHashTableFromHeader(Data[Offset..]);
		}

		private byte[] BuildBBADirectory(List<BBADataEntry> Files, byte[] FileDictionary)
		{
			using MemoryStream Directory = new();

			BBADirectory RawDirectory = new((uint)FileDictionary.Length + BBADirectory.Size, (uint)Files.Count);
			Directory.Write(RawDirectory.Serialize());
			Directory.Write(FileDictionary);

			uint HashTableSize = BBAFileHashTable.CalculateHashTableSize((uint)Files.Count);
			BBAFileHashTable HashTableData = new(HashTableSize);
			Span<byte> HashTable = HashTableData.SerializeHashTable(Files);
			Directory.Write(BitConverter.GetBytes(HashTableData.TotalSize));
			Directory.Write(HashTable);

			byte[] Data = Directory.ToArray();
            Crypt.Encrypt(Data.AsSpan(), BBADirectory.Keys, IS_PRODUCT ? PROD_FILE_DELTA : DEMO_FILE_DELTA, IS_PRODUCT ? PROD_FILE_LOOP : DEMO_FILE_LOOP);

			return Data;
		}

		private static byte[] BuildFileDictionary(List<BBADataEntry> Files)
		{
			using MemoryStream FileDictionary = new();

			Dictionary<string, uint> EntryOffsets = [with(StringComparer.Ordinal)];
			Dictionary<string, int> EntryIndices = [with(StringComparer.Ordinal)];
			Dictionary<string, List<int>> Children = [with(StringComparer.Ordinal)];

			uint TotalSize = 0;
			for (int i = 0; i < Files.Count; i++)
			{
				BBADataEntry Entry = Files[i];
				if (!EntryOffsets.TryAdd(Entry.FileName, TotalSize))
				{
					throw new InvalidDataException("Duplicate archive entry: " + Entry.FileName);
				}
				EntryIndices.Add(Entry.FileName, i);

				if (Entry.FileName != ".")
				{
					int Separator = Entry.FileName.LastIndexOf('\\');
					string Parent = Separator < 0 ? "." : Entry.FileName[..Separator];
					if (!Children.TryGetValue(Parent, out List<int> Siblings))
					{
						Siblings = [];
						Children.Add(Parent, Siblings);
					}

					Siblings.Add(i);
				}

				TotalSize += (uint)Entry.GetFullSizeWithPadding();
			}

			uint[] NextSiblingOffsets = new uint[Files.Count];
			Array.Fill(NextSiblingOffsets, uint.MaxValue);
			foreach (string Parent in Children.Keys)
			{
				if (!EntryIndices.TryGetValue(Parent, out int ParentIndex) ||
					Files[ParentIndex].GetDefinition().FileType != (uint)BBAArchiveDataEntryType.Directory)
				{
					throw new InvalidDataException("Archive entry has no parent directory: " + Parent);
				}

				List<int> Siblings = Children[Parent];
				for (int i = 0; i + 1 < Siblings.Count; i++)
				{
					NextSiblingOffsets[Siblings[i]] = EntryOffsets[Files[Siblings[i + 1]].FileName];
				}
			}

			uint Offset = BBAHeader.Size + BBADirectoryHeader.Size;
			for (int i = 0; i < Files.Count; i++)
			{
				BBADataEntry Element = Files[i];
				ref BBADataEntryDefinition Definition = ref Element.GetDefinition();
				Definition.NextFileOffset = NextSiblingOffsets[i];

				if (Definition.FileType != (uint)BBAArchiveDataEntryType.Directory)
				{
					Definition.FileOffset = Offset;
					Definition.NextDirectoryOffset = uint.MaxValue;
				}
				else if (Children.TryGetValue(Element.FileName, out List<int> ChildEntries))
				{
					Definition.NextDirectoryOffset = EntryOffsets[Files[ChildEntries[0]].FileName];
				}
				else
				{
					Definition.NextDirectoryOffset = uint.MaxValue;
				}

				Offset += Definition.CompressedFileSize;
				FileDictionary.Write(Element.Serialize());

				Console.WriteLine("[PACKED] Name: " + Element.FileName);
			}

			return FileDictionary.ToArray();
		}

		private void WriteFullBBAArchiveFile(List<BBADataEntry> Files, ChunkedDataStream TemporaryFileData)
		{
			BBAHeader Header = new();
			ArchiveFileStream.Write(Header.Serialize());

			byte[] FileDictionary = BuildFileDictionary(Files);
			byte[] Data = BuildBBADirectory(Files, FileDictionary);

			Crc32 CRC = new();
			CRC.Append(Data);

			BBADirectoryHeader DirectoryHeader = new(Header, (uint)TemporaryFileData.Length, (uint)Data.Length, CRC.GetCurrentHashAsUInt32());
			byte[] DirectoryHeaderData = DirectoryHeader.Encrypt(IS_PRODUCT ? PROD_HEAD_DELTA : DEMO_HEAD_DELTA, IS_PRODUCT ? PROD_HEAD_LOOP : DEMO_HEAD_LOOP);
			ArchiveFileStream.Write(DirectoryHeaderData);

			TemporaryFileData.CopyToAllDataAndDispose(ArchiveFileStream);

			ArchiveFileStream.Write(Data);

			ArchiveFileStream.SetLength(ArchiveFileStream.Position);
			ArchiveFileStream.Dispose();
        }
	}
}
