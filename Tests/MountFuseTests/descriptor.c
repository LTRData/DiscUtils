#define _POSIX_C_SOURCE 200809L
#define _FILE_OFFSET_BITS 64
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

/* Run only in the private mounts created by live.sh. */
static int check_mock(void)
{
    int original = open("a", O_RDWR);
    if (original < 0 || rename("a", "c") || rename("b", "a"))
    {
        perror("rename and reuse");
        return 1;
    }

    struct stat status;
    if (fstat(original, &status) || status.st_size != 4 ||
        ftruncate(original, 2) || pwrite(original, "X", 1, 1) != 1)
    {
        fprintf(stderr, "descriptor metadata or write failed\n");
        return 1;
    }

    unsigned char data[4];
    int replacement = open("a", O_RDONLY);
    if (replacement < 0 || pread(replacement, data, sizeof(data), 0) != 3 ||
        memcmp(data, "\x09\x09\x09", 3) || close(replacement) ||
        pread(original, data, sizeof(data), 0) != 2 || data[0] != 1 || data[1] != 'X' ||
        close(original))
    {
        fprintf(stderr, "descriptor or replacement data differs\n");
        return 1;
    }

    return 0;
}

#define CHECK(expr) do { \
    if (!(expr)) { \
        fprintf(stderr, "%s failed (errno %d)\n", #expr, errno); \
        return 1; \
    } \
} while (0)

/* FUSE release can arrive after close returns. Only retry EBUSY when the
 * previous descriptor is closed. Conflicts with live descriptors must fail. */
static int wait_for_release(int attempt)
{
    if (errno != EBUSY || attempt >= 50)
    {
        return 0;
    }

    struct timespec delay = { .tv_nsec = 10000000 };
    return nanosleep(&delay, NULL) == 0;
}

static int open_after_close(const char *path, int flags)
{
    int fd;
    int attempt = 0;
    do
    {
        fd = open(path, flags, 0600);
    } while (fd < 0 && wait_for_release(attempt++));
    return fd;
}

static int unlink_after_close(const char *path)
{
    int result;
    int attempt = 0;
    do
    {
        result = unlink(path);
    } while (result < 0 && wait_for_release(attempt++));
    return result;
}

static int check_contents(const char *path, const char *expected)
{
    char data[16];
    size_t size = strlen(expected);
    int fd = open_after_close(path, O_RDONLY);
    CHECK(fd >= 0);
    CHECK(size < sizeof(data));
    CHECK(read(fd, data, sizeof(data)) == (ssize_t)size);
    CHECK(memcmp(data, expected, size) == 0);
    CHECK(close(fd) == 0);
    return 0;
}

static int check_append(const char *path, const char *expected)
{
    int fd = open_after_close(path, O_WRONLY | O_APPEND);
    CHECK(fd >= 0);
    char byte;
    CHECK(read(fd, &byte, 1) == -1 && errno == EBADF);
    CHECK(write(fd, "X", 1) == 1);
    CHECK(lseek(fd, 0, SEEK_SET) == 0);
    CHECK(write(fd, "Y", 1) == 1);
    CHECK(fsync(fd) == 0);
    CHECK(close(fd) == 0);
    return check_contents(path, expected);
}

static int check_ntfs(int read_only)
{
    struct stat base, alias, stream;
    CHECK(stat("BASE.TXT", &base) == 0);
    CHECK(stat("ALIAS.TXT", &alias) == 0);
    CHECK(stat("ALIAS.TXT:extra", &stream) == 0);
    CHECK(base.st_nlink == 3 && alias.st_nlink == 3);
    CHECK(base.st_size == 4 && stream.st_size == 6);
    CHECK(check_contents("ALIAS.TXT", "base") == 0);
    CHECK(check_contents("BASE.TXT:extra", "stream") == 0);

    if (read_only)
    {
        CHECK(truncate("ALIAS.TXT:extra", 0) == -1 && errno == EROFS);
        CHECK(unlink("DROP.TXT") == -1 && errno == EROFS);
        CHECK(check_contents("ALIAS.TXT:extra", "stream") == 0);
        CHECK(check_contents("DROP.TXT", "base") == 0);
        return 0;
    }

    /* A retained stream also protects its owner's other names. */
    int fd = open_after_close("ALIAS.TXT:extra", O_RDWR);
    CHECK(fd >= 0);
    CHECK(truncate("BASE.TXT", 0) == -1 && errno == EBUSY);
    CHECK(unlink("BASE.TXT:extra") == -1 && errno == EBUSY);
    CHECK(rename("BASE.TXT", "MOVED.TXT") == -1 && errno == EBUSY);
    CHECK(unlink("DROP.TXT") == -1 && errno == EBUSY);
    CHECK(ftruncate(fd, 3) == 0);
    CHECK(pwrite(fd, "X", 1, 2) == 1);
    CHECK(fsync(fd) == 0);
    CHECK(fstat(fd, &stream) == 0 && stream.st_size == 3);
    CHECK(close(fd) == 0);
    CHECK(check_contents("BASE.TXT:extra", "stX") == 0);
    CHECK(check_contents("BASE.TXT", "base") == 0);

    fd = open_after_close("BASE.TXT:temp", O_CREAT | O_EXCL | O_WRONLY);
    CHECK(fd >= 0);
    CHECK(write(fd, "temp", 4) == 4);
    CHECK(close(fd) == 0);
    CHECK(check_contents("ALIAS.TXT:temp", "temp") == 0);
    CHECK(unlink_after_close("BASE.TXT:temp") == 0);
    CHECK(stat("BASE.TXT:temp", &stream) == -1 && errno == ENOENT);

    fd = open_after_close("ALIAS.TXT", O_RDWR);
    CHECK(fd >= 0);
    CHECK(pwrite(fd, "B", 1, 0) == 1);
    CHECK(close(fd) == 0);
    CHECK(unlink_after_close("DROP.TXT") == 0);
    CHECK(stat("DROP.TXT", &alias) == -1 && errno == ENOENT);
    CHECK(stat("BASE.TXT", &base) == 0 && base.st_nlink == 2);
    CHECK(check_contents("BASE.TXT", "Base") == 0);
    CHECK(check_append("ALIAS.TXT", "BaseXY") == 0);
    CHECK(check_contents("BASE.TXT", "BaseXY") == 0);
    CHECK(check_contents("ALIAS.TXT:extra", "stX") == 0);
    return 0;
}

int main(int argc, char **argv)
{
    if (argc == 1)
    {
        return check_mock();
    }

    if (argc == 2 && !strcmp(argv[1], "fat"))
    {
        return check_append("FINAL.TXT", "abcdXY");
    }

    if (argc == 2 && (!strcmp(argv[1], "ntfs") || !strcmp(argv[1], "ntfs-ro")))
    {
        return check_ntfs(!strcmp(argv[1], "ntfs-ro"));
    }

    return 2;
}
