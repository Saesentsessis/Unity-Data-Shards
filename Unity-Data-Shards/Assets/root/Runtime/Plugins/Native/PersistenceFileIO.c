// Unity Data Shards: allocation-free file operations for platforms that link native code statically (iOS, WebGL),
// called from ShimFileOperations.cs through DllImport("__Internal").
//
// Why a C shim rather than P/Invoking the C library directly:
// - open() and fcntl() are variadic. Apple's arm64 ABI passes variadic arguments on the stack, and Emscripten passes
//   them through a pointer into linear memory, so a P/Invoke declaring open(path, flags, mode) as a plain function
//   would hand either platform a garbage mode. Here the compiler sees the real prototypes.
// - IL2CPP declares "__Internal" imports itself; a declaration named like a C library function could collide with
//   the system headers it includes. Every function here has a uds_ prefix.
// - errno values differ (Emscripten uses WASI's numbering), so results are mapped to the codes below in C.
//
// Every function returns UDS_OK or one of the UDS_* codes; *native_error receives errno for the message.

#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#define UDS_OK 0
#define UDS_NOT_FOUND 1
#define UDS_ACCESS_DENIED 2
#define UDS_EXISTS 3
#define UDS_END_OF_FILE 4
#define UDS_OTHER 5

#define UDS_COPY_BYTES 16384
#define UDS_PATH_BYTES 1024

static int uds_code(int error)
{
	switch (error)
	{
		case ENOENT:
		case ENOTDIR:
			return UDS_NOT_FOUND;
		case EACCES:
		case EPERM:
			return UDS_ACCESS_DENIED;
		case EEXIST:
			return UDS_EXISTS;
		default:
			return UDS_OTHER;
	}
}

static int uds_fail(int* native_error)
{
	*native_error = errno;
	return uds_code(errno);
}

static int uds_open(const char* path, int flags)
{
	int file;

	do
		file = open(path, flags | O_CLOEXEC, 0666);
	while (file < 0 && errno == EINTR);

	return file;
}

static int uds_write_all(int file, const uint8_t* data, int64_t length)
{
	while (length > 0)
	{
		ssize_t written = write(file, data, (size_t)length);

		if (written < 0)
		{
			if (errno == EINTR)
				continue;

			return -1;
		}

		data += written;
		length -= written;
	}

	return 0;
}

// fsync on every platform here: the durability FileStream.Flush(true) gives on Mono. On Emscripten it is a no-op;
// FileStorage syncs IndexedDB itself.
static int uds_sync(int file)
{
	return fsync(file);
}

int uds_file_exists(const char* path, int32_t* exists, int32_t* native_error)
{
	struct stat info;

	if (stat(path, &info) == 0)
	{
		*exists = S_ISREG(info.st_mode) ? 1 : 0;
		return UDS_OK;
	}

	*exists = 0;
	return errno == ENOENT || errno == ENOTDIR ? UDS_OK : uds_fail(native_error);
}

int uds_directory_exists(const char* path, int32_t* exists, int32_t* native_error)
{
	struct stat info;

	if (stat(path, &info) == 0)
	{
		*exists = S_ISDIR(info.st_mode) ? 1 : 0;
		return UDS_OK;
	}

	*exists = 0;
	return errno == ENOENT || errno == ENOTDIR ? UDS_OK : uds_fail(native_error);
}

// *length is -1 for a missing file or a folder.
int uds_file_length(const char* path, int64_t* length, int32_t* native_error)
{
	struct stat info;

	if (stat(path, &info) == 0)
	{
		*length = S_ISREG(info.st_mode) ? (int64_t)info.st_size : -1;
		return UDS_OK;
	}

	*length = -1;
	return errno == ENOENT || errno == ENOTDIR ? UDS_OK : uds_fail(native_error);
}

// mkdir -p: every missing folder of path.
int uds_create_directory(const char* path, int32_t* native_error)
{
	char buffer[UDS_PATH_BYTES];
	size_t length = strlen(path);

	if (length == 0 || length >= sizeof(buffer))
	{
		*native_error = ENAMETOOLONG;
		return UDS_OTHER;
	}

	memcpy(buffer, path, length + 1);

	for (size_t i = 1; i <= length; i++)
	{
		if (buffer[i] != '/' && buffer[i] != '\0')
			continue;

		char saved = buffer[i];
		buffer[i] = '\0';

		if (mkdir(buffer, 0775) != 0 && errno != EEXIST)
			return uds_fail(native_error);

		buffer[i] = saved;
	}

	return UDS_OK;
}

int uds_write_and_flush(const char* path, const uint8_t* data, int64_t length, int32_t* native_error)
{
	int file = uds_open(path, O_WRONLY | O_CREAT | O_TRUNC);

	if (file < 0)
		return uds_fail(native_error);

	if (uds_write_all(file, data, length) != 0 || uds_sync(file) != 0)
	{
		int code = uds_fail(native_error);
		close(file);
		return code;
	}

	return close(file) == 0 ? UDS_OK : uds_fail(native_error);
}

int uds_copy_and_flush(const char* source, const char* destination, int32_t* native_error)
{
	int input = uds_open(source, O_RDONLY);

	if (input < 0)
		return uds_fail(native_error);

	int output = uds_open(destination, O_WRONLY | O_CREAT | O_TRUNC);

	if (output < 0)
	{
		int code = uds_fail(native_error);
		close(input);
		return code;
	}

	uint8_t buffer[UDS_COPY_BYTES];
	int code = UDS_OK;

	while (1)
	{
		ssize_t read_bytes = read(input, buffer, sizeof(buffer));

		if (read_bytes < 0)
		{
			if (errno == EINTR)
				continue;

			code = uds_fail(native_error);
			break;
		}

		if (read_bytes == 0)
			break;

		if (uds_write_all(output, buffer, read_bytes) != 0)
		{
			code = uds_fail(native_error);
			break;
		}
	}

	if (code == UDS_OK && uds_sync(output) != 0)
		code = uds_fail(native_error);

	close(input);

	if (close(output) != 0 && code == UDS_OK)
		code = uds_fail(native_error);

	return code;
}

// Refuses an existing destination, as File.Move does (rename would replace it).
int uds_move(const char* source, const char* destination, int32_t* native_error)
{
	if (access(destination, F_OK) == 0)
	{
		*native_error = EEXIST;
		return UDS_EXISTS;
	}

	return rename(source, destination) == 0 ? UDS_OK : uds_fail(native_error);
}

// A missing file (or folder) is not an error.
int uds_delete(const char* path, int32_t* native_error)
{
	if (unlink(path) == 0 || errno == ENOENT || errno == ENOTDIR)
		return UDS_OK;

	return uds_fail(native_error);
}

// Reads exactly length bytes; UDS_END_OF_FILE when the file is shorter.
int uds_read_exactly(const char* path, uint8_t* destination, int64_t length, int32_t* native_error)
{
	int file = uds_open(path, O_RDONLY);

	if (file < 0)
		return uds_fail(native_error);

	int code = UDS_OK;

	while (length > 0)
	{
		ssize_t read_bytes = read(file, destination, (size_t)length);

		if (read_bytes < 0)
		{
			if (errno == EINTR)
				continue;

			code = uds_fail(native_error);
			break;
		}

		if (read_bytes == 0)
		{
			code = UDS_END_OF_FILE;
			break;
		}

		destination += read_bytes;
		length -= read_bytes;
	}

	close(file);
	return code;
}
