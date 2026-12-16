using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Android save storage. The base <see cref="StorageWindows"/> implementation is
	/// already Android-safe by design (everything is rooted at
	/// <c>Application.persistentDataPath</c> via <c>Path.Combine</c>, never an
	/// absolute Windows path), so this subclass only hardens the read/write path:
	/// payloads are staged into a <c>.tmp</c> sidecar, flushed to disk, then
	/// atomically moved/replaced over the destination with the previous bytes kept
	/// in a <c>.bak</c> sidecar until the new file is safely in place. The only
	/// valid save file is never deleted before its replacement exists, so a
	/// kill/backgrounding mid-flush can never leave a truncated or missing
	/// <c>SaveData/*.br*</c> file behind — and if a kill does land in the middle of
	/// the swap, <see cref="PlatformLoadData{T}"/> recovers the newest complete
	/// <c>.bak</c>/<c>.tmp</c> sidecar instead of reporting the save as lost.
	/// The swap itself is always the <c>rename(2)</c>-based <see cref="File.Move(string, string)"/>
	/// sequence on Android: <see cref="File.Replace(string, string, string)"/> is compiled
	/// out because Mono/.NET implements its backup step with a <c>link()</c> hardlink that
	/// Android SELinux denies on app storage (see <see cref="ReplaceWithBackup"/>).
	/// </summary>
	public class StorageAndroid : StorageWindows
	{
		private const string TEMP_WRITE_AFFIX = ".tmp";

		private const string BACKUP_WRITE_AFFIX = ".bak";

#if UNITY_ANDROID && !UNITY_EDITOR
		// Android player builds never touch File.Replace. Mono/.NET creates the
		// "previous file" copy of File.Replace with a POSIX link() hardlink, and SELinux
		// denies that on /storage/emulated/0/Android/data/...:
		//   avc: denied { link } for ... name="GameProgress0.brp"
		// On the RP6 (permissive) the call still went through with log noise only, but on
		// an enforcing Android 13-15 device link() fails and every save would be recorded
		// as an IOException. rename(2) - the primitive behind File.Move - is explicitly
		// allowed there, so the staged .bak/.tmp swap below is used unconditionally and
		// the File.Replace branch is compiled out of the player (no call site, no probe
		// state, no link() syscall on the save path).
#else
		/// <summary>
		/// Cached probe result for <see cref="File.Replace(string, string, string)"/>.
		/// Only used off Android (desktop player / Editor): some runtimes and filesystems
		/// reject the call with an <see cref="IOException"/> on the rename or
		/// copy-attributes step, so probing once and remembering the answer keeps every
		/// later save out of a throw/catch round trip. Static because the answer is a
		/// property of the platform (and the storage volume), not of an instance.
		/// </summary>
		private static bool s_fileReplaceSupported = true;
#endif

		public StorageAndroid(string storageDirectory)
			: base(storageDirectory)
		{
		}

		public override void PlatformSaveData<T>(SaveTransaction<T> saveTransaction)
		{
			CreateDirectoryForTransaction(saveTransaction);
			SaveDataAtomically(saveTransaction);
		}

		private void SaveDataAtomically<T>(SaveTransaction<T> saveTransaction) where T : class
		{
			string destinationPath = saveTransaction.FullPath;
			string tempPath = destinationPath + TEMP_WRITE_AFFIX;
			string backupPath = destinationPath + BACKUP_WRITE_AFFIX;
			FileStream fileStream = null;
			try
			{
				// A stale .tmp left behind by a foreign owner (adb push / MTP as
				// shell:0644) is group-readable but not writable by the app UID;
				// File.Create would open it O_WRONLY|O_CREAT|O_TRUNC and throw
				// UnauthorizedAccessException even though the SaveData directory is
				// group-writable. Remove it first so a fresh app-owned file is created.
				TryDeleteFile(tempPath);
				fileStream = File.Create(tempPath);
				// STREAM OWNERSHIP: the Reptile serializers close the stream they are
				// given before WriteToStream returns — RawDataSerializer wraps it in
				// `new BinaryWriter(stream, Encoding.UTF8)` (leaveOpen:false) and calls
				// Close(), CompressedGameSaveDataSerializer wraps it in a GZipStream
				// (leaveOpen:false) and calls Close(). Both of those Close() calls used to
				// dispose THIS FileStream, so the fsync below threw
				// ObjectDisposedException ("Stream has been closed") on every single save
				// and the workaround then reopened the staged file just to flush it
				// (logcat 2026-12-06 23:17:38 / 23:18:39 / 23:19:06).
				// Handing them NonClosingStreamWrapper keeps the FileStream open (their
				// Close() only flushes), so one open handle covers write + fsync + dispose.
				NonClosingStreamWrapper nonClosingStream = new NonClosingStreamWrapper(fileStream);
				WriteToStream(nonClosingStream, saveTransaction);
				// Flush the OS/write cache before the replace: a kill between the
				// move and the next fsync must never publish a temp file whose
				// bytes are still in flight.
				bool streamClosedBySerializer = false;
				try
				{
					// Pull any bytes a serializer may still be holding in its own buffer,
					// then force the FileStream down to the device.
					nonClosingStream.Flush();
					fileStream.Flush(true);
				}
				catch (ObjectDisposedException)
				{
					// Defensive safety net only: with the wrapper in place this is not
					// reachable for the shipped serializers (CanWrite is NOT cleared by
					// Dispose on Mono/.NET, so a real flush is the only reliable probe).
					streamClosedBySerializer = true;
				}
				fileStream.Dispose();
				fileStream = null;
				if (streamClosedBySerializer)
				{
					// Durability is still required: whoever closed the stream only pushed
					// the bytes into the OS page cache. Reopen the staged file without
					// destroying it and force the flush-to-disk. FileMode.Open keeps the
					// existing bytes and opens at offset 0 (only FileMode.Create/Truncate
					// would truncate); FileAccess.Write is enough because Flush(true) only
					// issues the fsync.
					using (FileStream syncStream = File.Open(tempPath, FileMode.Open, FileAccess.Write, FileShare.None))
					{
						syncStream.Flush(true);
					}
				}
				if (File.Exists(destinationPath))
				{
					// Atomic swap; the destination's previous bytes are preserved
					// in backupPath until the new file is safely in place.
					ReplaceWithBackup(tempPath, destinationPath, backupPath);
				}
				else
				{
					// First save for this file: nothing to preserve, move is atomic
					// within the same directory.
					File.Move(tempPath, destinationPath);
				}
				// Only now (destination safely in place) is the backup disposable.
				TryDeleteFile(backupPath);
				saveTransaction.ChangeStatus(ATransaction.TransactionStatus.SUCCESS);
			}
			catch (DirectoryNotFoundException exception)
			{
				SetTransactionExceptionStatus(saveTransaction, exception);
			}
			catch (UnauthorizedAccessException unauthorizedException)
			{
				Debug.LogWarning("[Android][Storage] UnauthorizedAccessException saving '" + destinationPath + "': " + unauthorizedException.Message);
				saveTransaction.ChangeStatus(ATransaction.TransactionStatus.NO_ACCESS);
			}
			catch (IOException exception)
			{
				SetTransactionExceptionStatus(saveTransaction, exception);
			}
			finally
			{
				if (fileStream != null)
				{
					fileStream.Dispose();
				}
				// Never delete the temp file while the destination is missing: in
				// that state it is the only complete copy left and must survive for
				// recovery (the next save recreates/truncates it anyway).
				if (File.Exists(destinationPath))
				{
					TryDeleteFile(tempPath);
				}
			}
		}

		/// <summary>
		/// Loads the primary file and, when it is missing or corrupt, recovers the newest
		/// complete <c>.bak</c>/<c>.tmp</c> sidecar left behind by an interrupted atomic
		/// swap. The recovery runs BEFORE the transaction is published as done: callers
		/// (<see cref="TransactionYieldInstruction"/>, AUserSaveDataLoader and friends)
		/// poll <c>IsDone</c> from the main thread and immediately branch on the status, so
		/// a premature FILE_NOT_FOUND/CORRUPTED_DATA would send them down the "no save"
		/// path while the storage thread was still repairing the file.
		/// </summary>
		public override void PlatformLoadData<T>(LoadTransaction<T> loadTransaction)
		{
			string destinationPath = loadTransaction.FullPath;
			ATransaction.TransactionStatus status;
			Exception exception = null;
			if (File.Exists(destinationPath))
			{
				status = ReadDataFile(loadTransaction, destinationPath, out exception);
			}
			else
			{
				status = ATransaction.TransactionStatus.FILE_NOT_FOUND;
			}
			if (status == ATransaction.TransactionStatus.SUCCESS)
			{
				loadTransaction.ChangeStatus(ATransaction.TransactionStatus.SUCCESS);
				return;
			}
			if ((status == ATransaction.TransactionStatus.FILE_NOT_FOUND || status == ATransaction.TransactionStatus.CORRUPTED_DATA) && TryRecoverFromSidecarCopies(loadTransaction, status))
			{
				return;
			}
			// Nothing recoverable: report the primary verdict (exactly one terminal
			// status is published per transaction, as the base implementation does).
			if (exception != null)
			{
				loadTransaction.Exception = exception;
			}
			loadTransaction.ChangeStatus(status);
		}

		/// <summary>
		/// Reads <paramref name="path"/> into <paramref name="loadTransaction"/> and
		/// returns the resulting <see cref="ATransaction.TransactionStatus"/> WITHOUT
		/// publishing it, so the caller can try a sidecar recovery first.
		/// The status ladder mirrors <see cref="StorageWindows.PlatformLoadData{T}"/> /
		/// its private LoadData 1:1, plus the two "these bytes are not a valid save"
		/// exceptions that the base implementation lets escape and that would otherwise
		/// kill the transaction thread.
		/// </summary>
		private ATransaction.TransactionStatus ReadDataFile<T>(LoadTransaction<T> loadTransaction, string path, out Exception exception) where T : class
		{
			exception = null;
			FileStream fileStream = null;
			try
			{
				fileStream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
				ReadFromStream(fileStream, loadTransaction);
				return ATransaction.TransactionStatus.SUCCESS;
			}
			catch (EndOfStreamException)
			{
				return ATransaction.TransactionStatus.CORRUPTED_DATA;
			}
			catch (ArgumentException)
			{
				return ATransaction.TransactionStatus.CORRUPTED_DATA;
			}
			catch (UnauthorizedAccessException unauthorizedException)
			{
				Debug.LogWarning("[Android][Storage] UnauthorizedAccessException reading '" + path + "': " + unauthorizedException.Message);
				return ATransaction.TransactionStatus.NO_ACCESS;
			}
			catch (FileNotFoundException)
			{
				return ATransaction.TransactionStatus.FILE_NOT_FOUND;
			}
			catch (DirectoryNotFoundException directoryNotFoundException)
			{
				// DirectoryNotFoundException is an IOException, so the base implementation
				// records it as EXCEPTION instead of FILE_NOT_FOUND; keep that behaviour.
				exception = directoryNotFoundException;
				return ATransaction.TransactionStatus.EXCEPTION;
			}
			catch (IOException ioException)
			{
				exception = ioException;
				return ATransaction.TransactionStatus.EXCEPTION;
			}
			catch (KeyNotFoundException)
			{
				return ATransaction.TransactionStatus.CORRUPTED_DATA;
			}
			catch (IncorrectFormatException)
			{
				// The file exists but does not carry this repository's format marker.
				return ATransaction.TransactionStatus.CORRUPTED_DATA;
			}
			catch (InvalidDataException)
			{
				// Truncated/undecodable gzip stream: a half-written save, not an IO fault.
				return ATransaction.TransactionStatus.CORRUPTED_DATA;
			}
			finally
			{
				fileStream?.Dispose();
			}
		}

		private bool TryRecoverFromSidecarCopies<T>(LoadTransaction<T> loadTransaction, ATransaction.TransactionStatus primaryStatus) where T : class
		{
			string destinationPath = loadTransaction.FullPath;
			string backupPath = destinationPath + BACKUP_WRITE_AFFIX;
			string tempPath = destinationPath + TEMP_WRITE_AFFIX;
			bool sawSidecar = false;
			if (IsUsableSidecarCopy(backupPath))
			{
				sawSidecar = true;
				if (TryLoadFromSidecarCopy(loadTransaction, backupPath, primaryStatus))
				{
					return true;
				}
			}
			if (IsUsableSidecarCopy(tempPath))
			{
				sawSidecar = true;
				if (TryLoadFromSidecarCopy(loadTransaction, tempPath, primaryStatus))
				{
					return true;
				}
			}
			if (sawSidecar)
			{
				// Only warn when a sidecar existed but none of them loaded: a plain
				// first-run "no save file yet" must stay silent.
				Debug.LogWarning("[Android][Storage] Load reported " + primaryStatus + " for '" + destinationPath + "' and neither the .bak nor the .tmp copy held a complete save.");
			}
			return false;
		}

		private bool TryLoadFromSidecarCopy<T>(LoadTransaction<T> loadTransaction, string sidecarPath, ATransaction.TransactionStatus primaryStatus) where T : class
		{
			Exception exception;
			ATransaction.TransactionStatus sidecarStatus = ReadDataFile(loadTransaction, sidecarPath, out exception);
			if (sidecarStatus != ATransaction.TransactionStatus.SUCCESS)
			{
				Debug.LogWarning("[Android][Storage] Copy '" + sidecarPath + "' is not a usable save (" + sidecarStatus + ((exception == null) ? string.Empty : ": " + exception.Message) + ").");
				return false;
			}
			// Promote the recovered bytes back over the live path so every later load is a
			// plain primary read again. The sidecar stays untouched until the promoted
			// destination is safely on disk.
			Debug.LogWarning("[Android][Storage] RECOVERED '" + loadTransaction.FullPath + "' from '" + sidecarPath + "' after the primary load reported " + primaryStatus + ".");
			PromoteSidecarCopyToDestination(sidecarPath, loadTransaction.FullPath);
			loadTransaction.ChangeStatus(ATransaction.TransactionStatus.SUCCESS);
			return true;
		}

		private static bool IsUsableSidecarCopy(string path)
		{
			try
			{
				FileInfo sidecar = new FileInfo(path);
				return sidecar.Exists && sidecar.Length > 0L;
			}
			catch (IOException)
			{
				return false;
			}
			catch (UnauthorizedAccessException)
			{
				return false;
			}
		}

		private static void PromoteSidecarCopyToDestination(string sidecarPath, string destinationPath)
		{
			string promotePath = destinationPath + ".promote";
			try
			{
				// Never File.Copy(..., overwrite: true) straight over destinationPath:
				// that opens the destination for O_WRONLY|O_TRUNC and throws
				// UnauthorizedAccessException on a shell/MTP-pushed 0644 file. Copy
				// into a fresh app-owned staging file instead, flush it, then publish
				// it with rename(2)-based directory operations (never File.Replace,
				// which is FUSE-hostile on app storage). sidecarPath is never modified,
				// so a kill at any point still leaves it recoverable on the next launch.
				TryDeleteFile(promotePath);
				File.Copy(sidecarPath, promotePath, true);
				// Durability: make the staged bytes survive a kill before the rename.
				using (FileStream durabilityStream = File.Open(promotePath, FileMode.Open, FileAccess.Write, FileShare.None))
				{
					durabilityStream.Flush(true);
				}
				TryDeleteFile(destinationPath);
				File.Move(promotePath, destinationPath);
			}
			catch (IOException exception)
			{
				Debug.LogWarning("[Android][Storage] Recovered data from '" + sidecarPath + "' but could not promote it to '" + destinationPath + "': " + exception.Message);
			}
			catch (UnauthorizedAccessException exception)
			{
				Debug.LogWarning("[Android][Storage] Recovered data from '" + sidecarPath + "' but could not promote it to '" + destinationPath + "': " + exception.Message);
			}
			finally
			{
				try
				{
					if (File.Exists(promotePath))
					{
						File.Delete(promotePath);
					}
				}
				catch (IOException)
				{
				}
				catch (UnauthorizedAccessException)
				{
				}
			}
		}

		/// <summary>
		/// Replaces <paramref name="destinationPath"/> with <paramref name="tempPath"/>.
		/// Off Android <see cref="File.Replace(string, string, string)"/> is the primary
		/// path (atomic rename, previous bytes copied to <paramref name="backupPath"/>) and
		/// runtimes/filesystems that do not support it fall back to the staged move
		/// sequence below. On Android the staged move sequence is the ONLY path: Mono/.NET
		/// implements the File.Replace backup step with a POSIX <c>link()</c> hardlink,
		/// which SELinux denies on app storage (<c>avc: denied { link }</c>), so the call
		/// is compiled out completely and the swap runs on <c>rename(2)</c> — the primitive
		/// behind <see cref="File.Move(string, string)"/> — which is allowed there.
		/// The staged sequence always restores the previous save when the final move
		/// fails — the destination is never deleted before the new bytes are
		/// staged next to it.
		/// </summary>
		private static void ReplaceWithBackup(string tempPath, string destinationPath, string backupPath)
		{
			TryDeleteFile(backupPath);
#if UNITY_ANDROID && !UNITY_EDITOR
			// No File.Replace on Android: it would issue link(temp -> .bak), which SELinux
			// denies on /storage/emulated/0/Android/data/... . Straight to the rename()
			// swap: destination -> .bak (previous save preserved), temp -> destination.
#else
			if (s_fileReplaceSupported)
			{
				try
				{
					File.Replace(tempPath, destinationPath, backupPath);
					return;
				}
				catch (NotSupportedException exception)
				{
					// Covers PlatformNotSupportedException (and any runtime that
					// reports the operation as unsupported).
					DisableFileReplace(exception);
				}
				catch (NotImplementedException exception)
				{
					// Some runtimes/filesystem shims throw NotImplementedException
					// instead of NotSupportedException for File.Replace.
					DisableFileReplace(exception);
				}
				catch (IOException exception)
				{
					// Android FUSE/sdcardfs reports its hardlink / copy-attributes
					// quirk as a plain IOException. Only fall through when NOTHING was
					// published: both the staged temp file and the live destination must
					// still exist. If either one is gone, File.Replace already
					// consumed/produced a file and the staged move below could destroy the
					// only good save — rethrow so the transaction is recorded as failed
					// instead.
					if (!File.Exists(tempPath) || !File.Exists(destinationPath))
					{
						throw;
					}
					DisableFileReplace(exception);
				}
			}
#endif
			// Fallback (and the only Android path): stage the previous destination aside,
			// then move the new bytes in. If the final move fails, put the previous save
			// back. A failed File.Replace may have left a partial backup sidecar behind,
			// and File.Move refuses to overwrite, so clear it again first.
			TryDeleteFile(backupPath);
			File.Move(destinationPath, backupPath);
			try
			{
				File.Move(tempPath, destinationPath);
			}
			catch
			{
				try
				{
					if (!File.Exists(destinationPath) && File.Exists(backupPath))
					{
						File.Move(backupPath, destinationPath);
					}
				}
				catch (IOException)
				{
				}
				catch (UnauthorizedAccessException)
				{
				}
				throw;
			}
		}

#if !UNITY_ANDROID || UNITY_EDITOR
		private static void DisableFileReplace(Exception exception)
		{
			if (!s_fileReplaceSupported)
			{
				return;
			}
			s_fileReplaceSupported = false;
			Debug.LogWarning("[Android][Storage] File.Replace rejected by this volume (" + exception.GetType().Name + ": " + exception.Message + "); every later save uses the staged .bak/.tmp swap directly.");
		}
#endif

		private static void TryDeleteFile(string path)
		{
			try
			{
				if (File.Exists(path))
				{
					File.Delete(path);
				}
			}
			catch (IOException)
			{
			}
			catch (UnauthorizedAccessException)
			{
			}
		}

		/// <summary>
		/// Pass-through stream handed to the Reptile serializers so their
		/// <c>Close()</c>/<c>Dispose()</c> calls flush the payload instead of closing the
		/// <see cref="FileStream"/> that <see cref="SaveDataAtomically{T}"/> keeps open for
		/// the fsync and the atomic swap. The inner stream is owned by the caller and is
		/// never disposed from here.
		/// </summary>
		private sealed class NonClosingStreamWrapper : Stream
		{
			private readonly FileStream innerStream;

			public NonClosingStreamWrapper(FileStream innerStream)
			{
				this.innerStream = innerStream;
			}

			public override bool CanRead => innerStream.CanRead;

			public override bool CanSeek => innerStream.CanSeek;

			public override bool CanWrite => innerStream.CanWrite;

			public override long Length => innerStream.Length;

			public override long Position
			{
				get
				{
					return innerStream.Position;
				}
				set
				{
					innerStream.Position = value;
				}
			}

			public override void Flush()
			{
				innerStream.Flush();
			}

			public override int Read(byte[] buffer, int offset, int count)
			{
				return innerStream.Read(buffer, offset, count);
			}

			public override long Seek(long offset, SeekOrigin origin)
			{
				return innerStream.Seek(offset, origin);
			}

			public override void SetLength(long value)
			{
				innerStream.SetLength(value);
			}

			public override void Write(byte[] buffer, int offset, int count)
			{
				innerStream.Write(buffer, offset, count);
			}

			public override void Close()
			{
				// BinaryWriter.Close() / GZipStream.Close() land here.
				Dispose(true);
				GC.SuppressFinalize(this);
			}

			protected override void Dispose(bool disposing)
			{
				if (disposing)
				{
					try
					{
						innerStream.Flush();
					}
					catch (ObjectDisposedException)
					{
						// The caller already took its FileStream down; nothing left to flush.
					}
				}
				// Deliberately never disposes innerStream: SaveDataAtomically owns it.
				base.Dispose(disposing);
			}
		}
	}
}
