#import <AVFoundation/AVFoundation.h>
#import <Foundation/Foundation.h>
#import <stdatomic.h>

static atomic_bool requestInProgress;

int iva_camera_has_usage_description(void) {
    @autoreleasepool {
        id description = [NSBundle.mainBundle objectForInfoDictionaryKey:@"NSCameraUsageDescription"];
        return [description isKindOfClass:NSString.class] && [description length] > 0;
    }
}

int iva_camera_status(void) {
    @autoreleasepool {
        return (int)[AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeVideo];
    }
}

void iva_camera_request(void) {
    @autoreleasepool {
        if (!iva_camera_has_usage_description() ||
            iva_camera_status() != AVAuthorizationStatusNotDetermined ||
            atomic_exchange(&requestInProgress, true)) {
            return;
        }
        [AVCaptureDevice requestAccessForMediaType:AVMediaTypeVideo completionHandler:^(BOOL granted) {
            (void)granted;
            atomic_store(&requestInProgress, false);
        }];
    }
}
