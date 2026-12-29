#define _POSIX_C_SOURCE 200809L
#define _FILE_OFFSET_BITS 64
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

/* Run only in the private mock mount created by live.sh. */
int main(void)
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
