#import "patchouli_macos_fs.h"
#import <Foundation/Foundation.h>
#include <errno.h>
#include <sys/stat.h>

static void copy_string(const char* source, char* destination, size_t destination_len)
{
    if (destination_len == 0)
    {
        return;
    }

    strncpy(destination, source ? source : "", destination_len - 1);
    destination[destination_len - 1] = '\0';
}

static void copy_error(NSError* error, char* err, size_t err_len)
{
    if (err_len == 0)
    {
        return;
    }

    if (error != nil)
    {
        NSString* message = error.localizedDescription;
        copy_string(message.UTF8String, err, err_len);
    }
    else
    {
        copy_string("Unknown error.", err, err_len);
    }
}

static int error_result_code(NSError* error)
{
    if (([error.domain isEqualToString:NSCocoaErrorDomain] &&
         (error.code == NSFileReadNoPermissionError || error.code == NSFileWriteNoPermissionError)) ||
        ([error.domain isEqualToString:NSPOSIXErrorDomain] &&
         (error.code == EACCES || error.code == EPERM)))
    {
        return -2;
    }

    return -1;
}

int patchouli_resolve_path(const char* path, char* out, size_t out_len, char* err, size_t err_len)
{
    if (path == NULL || out == NULL || out_len == 0 || err == NULL || err_len == 0)
    {
        if (err != NULL && err_len > 0)
        {
            copy_string("Invalid arguments.", err, err_len);
        }
        return -1;
    }

    @autoreleasepool
    {
        NSString* path_string = [NSString stringWithUTF8String:path];
        if (path_string == nil)
        {
            copy_string("Path is not valid UTF-8.", err, err_len);
            return -1;
        }

        NSURL* url = [NSURL fileURLWithPath:path_string];

        // Resolve POSIX symlinks first.
        NSURL* resolved = url.URLByResolvingSymlinksInPath;

        // Then resolve Finder aliases / bookmark files.
        NSError* error = nil;
        NSNumber* is_alias = nil;
        if ([resolved getResourceValue:&is_alias forKey:NSURLIsAliasFileKey error:&error])
        {
            if (is_alias.boolValue)
            {
                NSURL* target = [NSURL URLByResolvingAliasFileAtURL:resolved
                                                            options:NSURLBookmarkResolutionWithoutUI
                                                              error:&error];
                if (target != nil)
                {
                    resolved = target;
                }
                else
                {
                    copy_error(error, err, err_len);
                    return error_result_code(error);
                }
            }
        }
        else if (error != nil && error_result_code(error) == -2)
        {
            copy_error(error, err, err_len);
            return -2;
        }

        const char* resolved_path = resolved.fileSystemRepresentation;
        if (resolved_path == NULL)
        {
            copy_string("Could not obtain filesystem representation.", err, err_len);
            return -1;
        }

        copy_string(resolved_path, out, out_len);
        return 0;
    }
}

static int file_status(NSURL* url, char* err, size_t err_len)
{
    NSFileManager* manager = [NSFileManager defaultManager];
    struct stat info;
    BOOL exists = stat(url.fileSystemRepresentation, &info) == 0;
    int failure = errno;
    if (!exists && failure != ENOENT && failure != ENOTDIR)
    {
        copy_string(strerror(failure), err, err_len);
        return failure == EACCES || failure == EPERM ? -2 : -1;
    }
    if (exists && !S_ISREG(info.st_mode))
    {
        copy_string("Expected a regular file.", err, err_len);
        return -1;
    }

    NSError* error = nil;
    NSNumber* ubiquitous = nil;
    BOOL queried = [url getResourceValue:&ubiquitous forKey:NSURLIsUbiquitousItemKey error:&error];
    if (!exists && !ubiquitous.boolValue)
    {
        if (error_result_code(error) == -2)
        {
            copy_error(error, err, err_len);
            return -2;
        }
        NSString* marker = [NSString stringWithFormat:@".%@.icloud", url.lastPathComponent];
        NSURL* placeholder = [url.URLByDeletingLastPathComponent URLByAppendingPathComponent:marker];
        if ([manager fileExistsAtPath:placeholder.path] &&
            ([manager isUbiquitousItemAtURL:placeholder] || [manager isUbiquitousItemAtURL:url]))
        {
            return 1;
        }
        copy_string("File not found.", err, err_len);
        return -3;
    }
    if (!queried)
    {
        copy_error(error, err, err_len);
        return error_result_code(error);
    }
    if (!ubiquitous.boolValue)
    {
        return 0;
    }

    NSString* status = nil;
    if (![url getResourceValue:&status forKey:NSURLUbiquitousItemDownloadingStatusKey error:&error])
    {
        copy_error(error, err, err_len);
        return error_result_code(error);
    }
    if (exists && ([status isEqualToString:NSURLUbiquitousItemDownloadingStatusCurrent] ||
                   [status isEqualToString:NSURLUbiquitousItemDownloadingStatusDownloaded]))
    {
        return 2;
    }
    return 1;
}

int patchouli_distinct_paths(const char* left, const char* right)
{
    struct stat a, b;
    return lstat(left, &a) == 0 && lstat(right, &b) == 0 &&
           (a.st_dev != b.st_dev || a.st_ino != b.st_ino);
}

int patchouli_file_status(const char* path, char* err, size_t err_len)
{
    @autoreleasepool
    {
        NSString* name = path ? [NSString stringWithUTF8String:path] : nil;
        if (!name.length || !err || !err_len)
        {
            return -1;
        }
        NSURL* url = [NSURL fileURLWithPath:name];
        int status = file_status(url, err, err_len);
        if (status == 1)
        {
            NSError* failure = nil;
            if ([url getResourceValue:&failure forKey:NSURLUbiquitousItemDownloadingErrorKey error:NULL] && failure)
            {
                copy_error(failure, err, err_len);
                return error_result_code(failure) == -2 ? -2 : -4;
            }
        }
        return status;
    }
}

int patchouli_materialize_file(const char* path, char* out, size_t out_len, char* err, size_t err_len,
    unsigned int timeout_ms)
{
    @autoreleasepool
    {
        NSString* name = path ? [NSString stringWithUTF8String:path] : nil;
        if (!name.length || !out || !out_len || !err || !err_len)
        {
            return -1;
        }

        NSURL* url = [NSURL fileURLWithPath:name];
        int status = file_status(url, err, err_len);
        if (status == 1)
        {
            NSNumber* downloading = nil;
            [url getResourceValue:&downloading forKey:NSURLUbiquitousItemIsDownloadingKey error:NULL];
            NSError* error = nil;
            if (!downloading.boolValue &&
                ![[NSFileManager defaultManager] startDownloadingUbiquitousItemAtURL:url error:&error])
            {
                copy_error(error, err, err_len);
                return error_result_code(error) == -2 ? -2 : -4;
            }

            NSTimeInterval deadline = NSProcessInfo.processInfo.systemUptime + timeout_ms / 1000.0;
            while (status == 1 && NSProcessInfo.processInfo.systemUptime < deadline)
            {
                [NSThread sleepForTimeInterval:0.05];
                status = patchouli_file_status(path, err, err_len);
            }
        }
        if (status == 0 || status == 2)
        {
            copy_string(path, out, out_len);
            return 0;
        }
        return status;
    }
}
