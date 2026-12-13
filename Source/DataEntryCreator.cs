using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Threading.Tasks;

namespace S7Packer.Source
{
	internal class DataEntryCreator(uint GlobalDelta, int GlobalLoopCount, bool IsProductVersion, 
		CompressionLevel GlobalLevel = CompressionLevel.SmallestSize, bool USE_CONCURRENT_PROCESSING = true)
	{
        private static List<string> GetFiles(string Input)
		{
			List<string> Files = [.. Directory.GetFiles(Input)];
			string[] Directories = Directory.GetDirectories(Input);
			for (int i = 0; i < Directories.Length; i++)
			{
				string Element = Directories[i];
				Files.Add(Element);
				Files.AddRange(GetFiles(Element));
			}

			return Files;
		}

        internal (List<BBADataEntry> Entries, ChunkedDataStream Data) GatherFileDataEntries(string InputFolderPath)
        {
            ChunkedDataStream TemporaryFileData = new();

            List<string> ElementsToPack = GetFiles(InputFolderPath);
			ElementsToPack.Insert(0, InputFolderPath);
			List<BBADataEntry> PackedFiles = [];

			int MaxDegreeOfParallelism = USE_CONCURRENT_PROCESSING ? Math.Max(1, Environment.ProcessorCount) : 1;
			for (int BatchStart = 0; BatchStart < ElementsToPack.Count; BatchStart += MaxDegreeOfParallelism)
			{
				int BatchCount = Math.Min(MaxDegreeOfParallelism, ElementsToPack.Count - BatchStart);
				MemoryStream[] ProcessedData = new MemoryStream[BatchCount];
				BBADataEntry[] ProcessedEntries = new BBADataEntry[BatchCount];

				try
				{
					void ProcessElement(int Index)
					{
						string Element = ElementsToPack[BatchStart + Index];
						if (File.Exists(Element))
						{
							(MemoryStream FileData, BBADataEntry Entry) = CreateDataEntry(InputFolderPath, Element);
							ProcessedData[Index] = FileData;
							if (Entry == null)
							{
								return;
							}

							ProcessedEntries[Index] = Entry;
						}
						else
						{
							ProcessedEntries[Index] = AddDirectoryData(InputFolderPath, Element);
						}
					}

					if (USE_CONCURRENT_PROCESSING && BatchCount > 1)
					{
						Parallel.For(0, BatchCount, new ParallelOptions
						{
							MaxDegreeOfParallelism = MaxDegreeOfParallelism
						}, ProcessElement);
					}
					else
					{
						for (int i = 0; i < BatchCount; i++)
						{
							ProcessElement(i);
						}
					}

					for (int i = 0; i < BatchCount; i++)
					{
						BBADataEntry Entry = ProcessedEntries[i];
						if (Entry == null)
						{
							continue;
						}

						PackedFiles.Add(Entry);
						if (ProcessedData[i] is MemoryStream FileData)
						{
							FileData.Position = 0;
							FileData.CopyTo(TemporaryFileData, Utility.ONE_MIB);
							FileData.Dispose();
							FileData = null;
						}
					}
				}
				finally
				{
					foreach (MemoryStream FileData in ProcessedData)
					{
						FileData?.Dispose();
					}
				}
			}

			return (PackedFiles, TemporaryFileData);
        }
        
        private static BBAArchiveDataEntryType GetOriginalFileTypeByName(string FileName)
		{
			if (string.IsNullOrEmpty(FileName))
			{
				return BBAArchiveDataEntryType.None;
			}

			string Extension = Path.GetExtension(FileName).ToLowerInvariant();
			foreach (var Element in BBADataEntry.FileTypeExtensions)
			{
				for (int i = 0; i < Element.Value.Count; i++)
				{
					if (string.Equals(Element.Value[i], Extension, StringComparison.Ordinal))
					{
						return Element.Key;
					}
				}
			}

			return BBAArchiveDataEntryType.Compressed;
		}

		private static (MemoryStream, BBADataEntry) AddRawFileData(string BasePath, string FullPath)
		{
			BBADataEntry Entry = SetupBasicDataEntry(BasePath, FullPath, BBAArchiveDataEntryType.None);
			ref BBADataEntryDefinition Definition = ref Entry.GetDefinition();

			MemoryStream TemporaryFileData = new((int)Definition.DecompressedFileSize);
			using FileStream Input = Utility.OpenInputFile(FullPath);
			if (Input == null)
			{
				TemporaryFileData.Dispose();
				return (null, null);
			}

            Crc32 CRC = new();
			byte[] Buffer = new byte[Math.Min(Utility.ONE_MIB, Input.Length - Input.Position)];
			long TotalLength = 0;

			int BytesRead;
			while ((BytesRead = Input.Read(Buffer, 0, Buffer.Length)) > 0)
			{
				CRC.Append(Buffer.AsSpan(0, BytesRead));
                TemporaryFileData.Write(Buffer, 0, BytesRead);
				TotalLength += BytesRead;
            }

			uint Length = (uint)TotalLength;
			Definition.DecompressedFileSize = Length;
            Definition.CompressedFileSize = Length;

			uint CRC32 = CRC.GetCurrentHashAsUInt32();
			Definition.DecompressedCRC32 = CRC32;
			Definition.CompressedCRC32 = CRC32;

            return (TemporaryFileData, Entry);
        }

		private (MemoryStream, BBADataEntry) AddGZIPCompressedData(string BasePath, string FullPath)
		{
			BBADataEntry Entry = SetupBasicDataEntry(BasePath, FullPath, BBAArchiveDataEntryType.Compressed);
			ref BBADataEntryDefinition Definition = ref Entry.GetDefinition();

			MemoryStream TemporaryFileData = new((int)Definition.DecompressedFileSize);
			using FileStream Input = Utility.OpenInputFile(FullPath);
			if (Input == null)
			{
				TemporaryFileData.Dispose();
				return (null, null);
			}

			Crc32 DecompressedCRC = new();
			Crc32 CompressedCRC = new();

			using (GZipStream GZIP = new(TemporaryFileData, GlobalLevel, true))
			{
				Utility.CopyToWithCRC(Input, GZIP, DecompressedCRC);
			}

			if (TemporaryFileData.Length == 0)
			{
				TemporaryFileData.Write(Utility.EMPTY_GZIP_STREAM);
			}

			TemporaryFileData.SetLength(TemporaryFileData.Position);
			Span<byte> CompressedData = TemporaryFileData.GetBuffer().AsSpan(0, (int)TemporaryFileData.Length);
			for (int Offset = 0; Offset < CompressedData.Length; Offset += Utility.ONE_MIB)
			{
				Span<byte> Block = CompressedData.Slice(Offset, Math.Min(Utility.ONE_MIB, CompressedData.Length - Offset));
				Crypt.EncryptCompressedChunk(Block, Definition.FileNameLength, IsProductVersion);
				CompressedCRC.Append(Block);
			}

			Definition.CompressedFileSize = (uint)CompressedData.Length;
			Definition.DecompressedCRC32 = DecompressedCRC.GetCurrentHashAsUInt32();
			Definition.CompressedCRC32 = CompressedCRC.GetCurrentHashAsUInt32();

			return (TemporaryFileData, Entry);
		}

		private (MemoryStream, BBADataEntry) AddTEAEncryptedData(string BasePath, string FullPath)
		{
			BBADataEntry Entry = SetupBasicDataEntry(BasePath, FullPath, BBAArchiveDataEntryType.TEA);
			ref BBADataEntryDefinition Definition = ref Entry.GetDefinition();

			MemoryStream TemporaryFileData = new((int)Definition.DecompressedFileSize);
			using FileStream Input = Utility.OpenInputFile(FullPath);
			if (Input == null)
			{
				TemporaryFileData.Dispose();
				return (null, null);
			}

			uint Delta = GlobalDelta;
			int LoopCount = GlobalLoopCount;

			Crc32 DecompressedCRC = new();
			Crc32 CompressedCRC = new();

			byte[] Buffer = new byte[Utility.ONE_MIB];
			long TotalLength = 0;
			int BytesRead;
			while ((BytesRead = Input.ReadAtLeast(Buffer, Buffer.Length, throwOnEndOfStream: false)) > 0)
			{
				DecompressedCRC.Append(Buffer.AsSpan(0, BytesRead));
				TotalLength += BytesRead;

				byte[] EncryptedBlock = Buffer;
				if (BytesRead < Buffer.Length)
				{
					int PaddedLength = Math.Max(Crypt.MIN_TEA_BLOCK_SIZE, (BytesRead + 3) & ~3);
					EncryptedBlock = new byte[PaddedLength];
					Buffer.AsSpan(0, BytesRead).CopyTo(EncryptedBlock);
				}

				Crypt.HandleTEAFile(EncryptedBlock, Definition.FileNameLength, Utility.ONE_MIB, Delta, LoopCount, true, USE_CONCURRENT_PROCESSING);
				CompressedCRC.Append(EncryptedBlock);
				TemporaryFileData.Write(EncryptedBlock);
				Definition.CompressedFileSize += (uint)EncryptedBlock.Length;

				if (BytesRead < Buffer.Length)
				{
					break;
				}
			}

			Definition.DecompressedFileSize = (uint)TotalLength;
			Definition.DecompressedCRC32 = DecompressedCRC.GetCurrentHashAsUInt32();
			Definition.CompressedCRC32 = CompressedCRC.GetCurrentHashAsUInt32();

			return (TemporaryFileData, Entry);
		}

        private (MemoryStream, BBADataEntry) CreateDataEntry(string BasePath, string FilePath)
		{
			BBAArchiveDataEntryType OriginalType = GetOriginalFileTypeByName(Utility.SanitizePath(BasePath, FilePath));
			if (OriginalType == BBAArchiveDataEntryType.Compressed)
			{
				return AddGZIPCompressedData(BasePath, FilePath);
			}
			if (OriginalType == BBAArchiveDataEntryType.TEA)
			{
				return AddTEAEncryptedData(BasePath, FilePath);
			}

			return AddRawFileData(BasePath, FilePath);
		}

        private static BBADataEntry SetupBasicDataEntry(string BasePath, string FilePath, BBAArchiveDataEntryType FileType)
		{
			BBADataEntry Entry = new();
			ref BBADataEntryDefinition Definition = ref Entry.GetDefinition();
			string Name = Utility.SanitizePath(BasePath, FilePath);

			Entry.FileName = Name;
			Definition.FileNameLength = (uint)Name.Length;
			Definition.FileNameOffset = (uint)Name.LastIndexOf('\\') + 1;
			Definition.FileType = (uint)FileType;
			Definition.TimeStamp = Utility.GetLastWriteTimeFromFileOrDirectory(FilePath);
			Definition.BlockSize = Utility.ONE_MIB;
			Definition.NextFileOffset = uint.MaxValue;
			Definition.NextDirectoryOffset = uint.MaxValue;

			FileInfo Info = new(FilePath);
			Definition.DecompressedFileSize = (uint)Info.Length;
			Definition.CompressedFileSize = 0;

			return Entry;
		}

        private static BBADataEntry AddDirectoryData(string BasePath, string FullPath)
		{
			BBADataEntry Entry = new();
			ref BBADataEntryDefinition Definition = ref Entry.GetDefinition();
			string Name = Utility.SanitizePath(BasePath, FullPath);

			Entry.FileName = Name;
			Definition.FileNameLength = (uint)Name.Length;
			Definition.FileNameOffset = (uint)Name.LastIndexOf('\\') + 1;
			Definition.FileType = (uint)BBAArchiveDataEntryType.Directory;
			Definition.DecompressedFileSize = 0;
			Definition.DecompressedCRC32 = 0;
			Definition.CompressedFileSize = 0;
			Definition.CompressedCRC32 = 0;
			Definition.FileOffset = 0;
			Definition.BlockSize = 0;
			Definition.TimeStamp = Utility.GetLastWriteTimeFromFileOrDirectory(FullPath);;

			return Entry;
		}
    }
}