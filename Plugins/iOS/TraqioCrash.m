// Traqio — native crash capture for the Unity player on iOS (HQ cmxs8rtu), opt-in
// (`TraqioSdk.Init(…, captureCrashes: true)`). A port of the native iOS SDK's reporter
// (packages/sdk-ios: TraqioCrashSignals.c + TraqioCrashReporter.swift — keep them in
// step), under its own `traq_ucrash_` prefix so a game that also links TraqioSDK never
// sees two definitions of one symbol.
//
// - Fatal signals (SIGABRT, SIGBUS, SIGFPE, SIGILL, SIGSEGV, SIGTRAP): the handler is
//   async-signal-safe plain C — open / write / clock_gettime / backtrace (warmed at
//   install) / sigaction / raise; no allocation, no lock, no Objective-C. Then the
//   PREVIOUS action is restored and the signal re-raised: Unity's own crash reporting,
//   another crash SDK or the system still get it.
// - Uncaught NSException: its name and callStackSymbols — never its `reason`, which can
//   carry app data — then the previous handler runs.
//
// The report (`key=value` lines, the native SDKs' format) is read back and DELETED by
// `traq_crash_take_pending` at the next launch; Runtime/TraqioErrors.cs parses it.
#import <Foundation/Foundation.h>
#include <dlfcn.h>
#include <execinfo.h>
#include <fcntl.h>
#include <signal.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

#define TQU_MAX_FRAMES 64
#define TQU_SIGNAL_COUNT 6

static const int tqu_signals[TQU_SIGNAL_COUNT] = {SIGABRT, SIGBUS, SIGFPE, SIGILL, SIGSEGV, SIGTRAP};
static const char *const tqu_names[TQU_SIGNAL_COUNT] = {"SIGABRT", "SIGBUS", "SIGFPE", "SIGILL", "SIGSEGV", "SIGTRAP"};
static struct sigaction tqu_previous[TQU_SIGNAL_COUNT];
static char *tqu_path = NULL;
static char *volatile tqu_header = NULL;
static volatile sig_atomic_t tqu_installed = 0;
static volatile sig_atomic_t tqu_in_handler = 0;
static volatile sig_atomic_t tqu_reported = 0;
static NSUncaughtExceptionHandler *tqu_previous_exception_handler = NULL;

static int tqu_index(int sig) {
  for (int i = 0; i < TQU_SIGNAL_COUNT; i++) {
    if (tqu_signals[i] == sig) return i;
  }
  return -1;
}

static void tqu_write_str(int fd, const char *s) {
  if (!s) return;
  size_t len = strlen(s);
  while (len > 0) {
    ssize_t n = write(fd, s, len);
    if (n <= 0) return;
    s += n;
    len -= (size_t)n;
  }
}

static void tqu_write_u64(int fd, unsigned long long v) {
  char buf[24];
  int i = (int)sizeof(buf);
  buf[--i] = '\0';
  do {
    buf[--i] = (char)('0' + (v % 10));
    v /= 10;
  } while (v && i > 0);
  tqu_write_str(fd, &buf[i]);
}

static void tqu_write_hex(int fd, unsigned long long v) {
  static const char digits[] = "0123456789abcdef";
  char buf[19];
  buf[0] = '0';
  buf[1] = 'x';
  for (int i = 0; i < 16; i++) buf[2 + i] = digits[(v >> (60 - 4 * i)) & 0xf];
  buf[18] = '\0';
  tqu_write_str(fd, buf);
}

static void tqu_write_report(int sig) {
  if (!tqu_path) return;
  int fd = open(tqu_path, O_WRONLY | O_CREAT | O_TRUNC, 0600);
  if (fd < 0) return;
  int i = tqu_index(sig);
  tqu_write_str(fd, "type=signal\nname=");
  tqu_write_str(fd, i < 0 ? "SIGNAL" : tqu_names[i]);
  tqu_write_str(fd, "\nts=");
  struct timespec now;
  if (clock_gettime(CLOCK_REALTIME, &now) == 0) {
    tqu_write_u64(fd, (unsigned long long)now.tv_sec * 1000ULL + (unsigned long long)(now.tv_nsec / 1000000));
  }
  tqu_write_str(fd, "\n");
  tqu_write_str(fd, tqu_header);
  void *frames[TQU_MAX_FRAMES];
  int count = backtrace(frames, TQU_MAX_FRAMES);
  for (int f = 0; f < count; f++) {
    tqu_write_str(fd, "frame=");
    tqu_write_hex(fd, (unsigned long long)(unsigned long)frames[f]);
    tqu_write_str(fd, "\n");
  }
  close(fd);
}

static void tqu_handler(int sig, siginfo_t *info, void *context) {
  (void)info;
  (void)context;
  // A second fault inside the handler, or an exception report already on disk: no write.
  if (!tqu_in_handler && !tqu_reported) {
    tqu_in_handler = 1;
    tqu_write_report(sig);
  }
  // Hand the signal on: the previous action, re-raised as soon as this handler returns.
  int i = tqu_index(sig);
  if (i >= 0) {
    sigaction(sig, &tqu_previous[i], NULL);
  } else {
    signal(sig, SIG_DFL);
  }
  raise(sig);
}

static void tqu_exception_handler(NSException *exception) {
  @try {
    NSMutableString *report = [NSMutableString string];
    NSString *name = [exception.name stringByReplacingOccurrencesOfString:@"\n" withString:@" "];
    long long ts = (long long)([NSDate date].timeIntervalSince1970 * 1000);
    [report appendFormat:@"type=exception\nname=%@\nts=%lld\n", name ?: @"NSException", ts];
    if (tqu_header) [report appendString:[NSString stringWithUTF8String:tqu_header] ?: @""];
    NSUInteger n = 0;
    for (NSString *symbol in exception.callStackSymbols) {
      if (n++ >= TQU_MAX_FRAMES) break;
      [report appendFormat:@"frame=%@\n", [symbol stringByReplacingOccurrencesOfString:@"\n" withString:@" "]];
    }
    // The reason never goes to disk.
    if (tqu_path && [report writeToFile:[NSString stringWithUTF8String:tqu_path] atomically:NO encoding:NSUTF8StringEncoding error:nil]) {
      // The SIGABRT that follows must not overwrite this richer report.
      tqu_reported = 1;
    }
  } @catch (NSException *ignored) {
    // Reporting must never hide the crash.
  }
  if (tqu_previous_exception_handler) tqu_previous_exception_handler(exception);
}

static NSString *tqu_directory(void) {
  NSURL *base = [NSFileManager.defaultManager URLsForDirectory:NSApplicationSupportDirectory inDomains:NSUserDomainMask].firstObject;
  NSString *root = base.path ?: NSTemporaryDirectory();
  return [root stringByAppendingPathComponent:@"app.traqio.unity"];
}

static NSString *tqu_report_path(void) {
  return [tqu_directory() stringByAppendingPathComponent:@"traqio-crash.report"];
}

// The image this code is linked into (UnityFramework since Unity 2019.3) and its load
// address: what symbolicating a signal's raw frames needs. The file name only, never the
// path (it names the device's container).
static NSString *tqu_image(void) {
  Dl_info info;
  if (dladdr((const void *)&tqu_image, &info) == 0 || !info.dli_fname) return nil;
  NSString *name = [NSString stringWithUTF8String:info.dli_fname].lastPathComponent;
  return [NSString stringWithFormat:@"%@ 0x%016lx", name, (unsigned long)info.dli_fbase];
}

// IL2CPP frees the string it is handed: a heap copy, or NULL.
const char *traq_crash_take_pending(void) {
  @try {
    NSString *path = tqu_report_path();
    NSData *data = [NSData dataWithContentsOfFile:path];
    if (!data) return NULL;
    [NSFileManager.defaultManager removeItemAtPath:path error:nil];
    NSString *text = [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
    return text.length > 0 ? strdup(text.UTF8String) : NULL;
  } @catch (NSException *ignored) {
    return NULL;
  }
}

// 1 = installed now, 0 = already installed (header refreshed), -1 = failed.
int traq_crash_install(const char *unity_header) {
  @try {
    NSString *dir = tqu_directory();
    [NSFileManager.defaultManager createDirectoryAtPath:dir withIntermediateDirectories:YES attributes:nil error:nil];
    NSOperatingSystemVersion os = NSProcessInfo.processInfo.operatingSystemVersion;
    NSMutableString *header = [NSMutableString stringWithUTF8String:unity_header ?: ""];
    [header appendFormat:@"osVersion=%ld.%ld.%ld\n", (long)os.majorVersion, (long)os.minorVersion, (long)os.patchVersion];
    NSString *image = tqu_image();
    if (image) [header appendFormat:@"image=%@\n", image];
    char *h = strdup(header.UTF8String);
    if (!h) return -1;
    if (tqu_installed) {
      // Never freed: a handler may be reading the old one right now.
      tqu_header = h;
      return 0;
    }
    tqu_path = strdup(tqu_report_path().UTF8String);
    if (!tqu_path) return -1;
    tqu_header = h;

    // Warm up: the first call may load the unwinder; never let that happen at crash time.
    void *warm[2];
    (void)backtrace(warm, 2);
    // An alternate stack for this (the main) thread: a stack overflow leaves no room on the normal one.
    stack_t ss;
    memset(&ss, 0, sizeof(ss));
    ss.ss_size = SIGSTKSZ > 65536 ? SIGSTKSZ : 65536;
    ss.ss_sp = malloc(ss.ss_size);
    if (ss.ss_sp && sigaltstack(&ss, NULL) != 0) free(ss.ss_sp);

    struct sigaction action;
    memset(&action, 0, sizeof(action));
    action.sa_sigaction = tqu_handler;
    action.sa_flags = SA_SIGINFO | SA_ONSTACK;
    sigemptyset(&action.sa_mask);
    for (int i = 0; i < TQU_SIGNAL_COUNT; i++) {
      if (sigaction(tqu_signals[i], &action, &tqu_previous[i]) != 0) {
        memset(&tqu_previous[i], 0, sizeof(tqu_previous[i]));
        tqu_previous[i].sa_handler = SIG_DFL;
      }
    }
    tqu_previous_exception_handler = NSGetUncaughtExceptionHandler();
    NSSetUncaughtExceptionHandler(&tqu_exception_handler);
    tqu_installed = 1;
    return 1;
  } @catch (NSException *ignored) {
    return -1;
  }
}
