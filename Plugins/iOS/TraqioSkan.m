#import <Foundation/Foundation.h>
#import <StoreKit/StoreKit.h>

// Native SKAdNetwork bridge called from Unity C# via [DllImport("__Internal")].
// No IDFA, no pasteboard — SKAN only.

void traq_registerSkan(void) {
  if (@available(iOS 15.4, *)) {
    [SKAdNetwork updatePostbackConversionValue:0 completionHandler:nil];
  } else {
    [SKAdNetwork registerAppForAdNetworkAttribution];
  }
}

void traq_updateConversionValue(int value) {
  if (@available(iOS 16.1, *)) {
    [SKAdNetwork updatePostbackConversionValue:value
                                   coarseValue:SKAdNetworkCoarseConversionValueMedium
                             completionHandler:nil];
  } else if (@available(iOS 15.4, *)) {
    [SKAdNetwork updatePostbackConversionValue:value completionHandler:nil];
  } else {
    [SKAdNetwork updateConversionValue:value];
  }
}
