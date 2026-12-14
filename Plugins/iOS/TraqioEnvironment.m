#import <Foundation/Foundation.h>
#import <TargetConditionals.h>
#include <string.h>

// What tells the environment on iOS, read from Unity C# (Runtime/TraqioEnvironment.cs
// maps it). Objective-C cannot ask StoreKit's AppTransaction, the documented answer: it is
// a Swift-only API. The receipt's file name is what remains.

// IL2CPP frees the string it is handed: always a heap copy, or NULL.
static const char *traq_copy(NSString *value) {
  return value.length > 0 ? strdup(value.UTF8String) : NULL;
}

int traq_isSimulator(void) {
#if TARGET_OS_SIMULATOR
  return 1;
#else
  return 0;
#endif
}

// "sandboxReceipt" on TestFlight and in App Review, "receipt" from the App Store.
const char *traq_receiptName(void) {
  return traq_copy(NSBundle.mainBundle.appStoreReceiptURL.lastPathComponent);
}

const char *traq_bundleVersion(void) {
  id build = [NSBundle.mainBundle objectForInfoDictionaryKey:@"CFBundleVersion"];
  return [build isKindOfClass:NSString.class] ? traq_copy(build) : NULL;
}
