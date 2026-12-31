#import <Cocoa/Cocoa.h>
#import <QuartzCore/QuartzCore.h>
#import <CoreGraphics/CoreGraphics.h>
#include <pthread.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include "mwf_quartz.h"

#define EVENT_QUEUE_CAP 4096

static int g_initialized = 0;
static int g_active = 0;
static volatile int g_wakeup_pending = 0;
static int g_cursor_hidden = 0;
static int g_cursor_shape = 0;
static uint32_t g_last_mods = 0;
static NSEventModifierFlags g_last_mod_flags = 0;
static NSMutableDictionary<NSNumber *, NSValue *> *g_windows = nil;

static MwfQzEvent g_event_queue[EVENT_QUEUE_CAP];
static int g_eq_head = 0;
static int g_eq_tail = 0;
static pthread_mutex_t g_eq_lock = PTHREAD_MUTEX_INITIALIZER;

static uint32_t now_ms(void) {
    NSTimeInterval t = [[NSProcessInfo processInfo] systemUptime];
    return (uint32_t)(t * 1000.0);
}

static void push_event(const MwfQzEvent *ev) {
    pthread_mutex_lock(&g_eq_lock);
    if (g_eq_head != g_eq_tail) {
        int last = (g_eq_tail + EVENT_QUEUE_CAP - 1) % EVENT_QUEUE_CAP;
        MwfQzEvent *prev = &g_event_queue[last];
        if (prev->hwnd_id == ev->hwnd_id) {
            if (ev->type == MWF_QZ_EVENT_POINTER_MOTION && prev->type == MWF_QZ_EVENT_POINTER_MOTION) {
                *prev = *ev;
                pthread_mutex_unlock(&g_eq_lock);
                return;
            }
            if (ev->type == MWF_QZ_EVENT_POINTER_AXIS && prev->type == MWF_QZ_EVENT_POINTER_AXIS) {
                prev->x = ev->x;
                prev->y = ev->y;
                prev->axis_v += ev->axis_v;
                prev->axis_h += ev->axis_h;
                prev->time_ms = ev->time_ms;
                pthread_mutex_unlock(&g_eq_lock);
                return;
            }
        }
    }
    int next = (g_eq_tail + 1) % EVENT_QUEUE_CAP;
    if (next != g_eq_head) {
        g_event_queue[g_eq_tail] = *ev;
        g_eq_tail = next;
    }
    pthread_mutex_unlock(&g_eq_lock);
}

static uint32_t convert_mods(NSEventModifierFlags flags) {
    uint32_t m = 0;
    if (flags & NSEventModifierFlagShift) m |= MWF_QZ_MOD_SHIFT;
    if (flags & NSEventModifierFlagControl) m |= MWF_QZ_MOD_CTRL;
    if (flags & NSEventModifierFlagOption) m |= MWF_QZ_MOD_ALT;
    if (flags & NSEventModifierFlagCommand) m |= MWF_QZ_MOD_SUPER;
    if (flags & NSEventModifierFlagCapsLock) m |= MWF_QZ_MOD_CAPS;
    if (flags & NSEventModifierFlagNumericPad) m |= MWF_QZ_MOD_NUM;
    return m;
}

static CGFloat primary_screen_height(void) {
    NSScreen *s = [NSScreen screens].firstObject;
    if (!s) return 1080.0;
    return s.frame.size.height;
}

static uint32_t utf32_from_event(NSEvent *ev) {
    NSString *chars = ev.characters;
    if (!chars || chars.length == 0) return 0;
    unichar c = [chars characterAtIndex:0];
    if (CFStringIsSurrogateHighCharacter(c) && chars.length > 1) {
        unichar c2 = [chars characterAtIndex:1];
        if (CFStringIsSurrogateLowCharacter(c2)) {
            return CFStringGetLongCharacterForSurrogatePair(c, c2);
        }
    }
    /* Ignore private-use function key codes (0xF700..0xF8FF) */
    if (c >= 0xF700 && c <= 0xF8FF) return 0;
    if (c == 0x7F) return 0x08; /* macOS Delete -> Backspace */
    return (uint32_t)c;
}

static NSCursor *cursor_for_shape(int shape) {
    switch (shape) {
        case 1: return [NSCursor crosshairCursor];
        case 2: return [NSCursor IBeamCursor];
        case 3: return [NSCursor arrowCursor];
        case 4: return [NSCursor pointingHandCursor];
        case 5: return [NSCursor resizeUpDownCursor];
        case 6: return [NSCursor resizeLeftRightCursor];
        case 7: return [NSCursor crosshairCursor];
        case 8: return [NSCursor crosshairCursor];
        case 9: return [NSCursor openHandCursor];
        case 10: return [NSCursor operationNotAllowedCursor];
        case 11: return [NSCursor arrowCursor];
        case 12: return [NSCursor arrowCursor];
        default: return [NSCursor arrowCursor];
    }
}

static void apply_cursor(void) {
    if (g_cursor_shape < 0 || g_cursor_hidden) {
        [NSCursor hide];
    } else {
        [NSCursor unhide];
        [cursor_for_shape(g_cursor_shape) set];
    }
}

@class MwfQzNSWindow;
@class MwfQzContentView;

struct MwfQzWindow {
    uint64_t hwnd_id;
    int is_popup;
    int width;      /* logical points */
    int height;     /* logical points */
    int buf_w;      /* physical pixels */
    int buf_h;      /* physical pixels */
    int buf_stride; /* bytes per row */
    uint32_t scale_120;
    uint8_t *pixels;
    MwfQzNSWindow *nswin;
    MwfQzContentView *view;
    MwfQzWindow *parent;
    int has_decorations;
    int visible;
    int destroyed;
    int in_programmatic_resize;
    int has_painted;
    NSTrackingArea *tracking_area;
};

static void ensure_buffer(MwfQzWindow *win) {
    if (!win || win->destroyed) return;
    double scale = win->scale_120 / 120.0;
    if (scale < 1.0) scale = 1.0;
    int pw = (int)llround(win->width * scale);
    int ph = (int)llround(win->height * scale);
    if (pw < 1) pw = 1;
    if (ph < 1) ph = 1;
    if (win->pixels && win->buf_w == pw && win->buf_h == ph) return;

    int stride = pw * 4;
    uint8_t *newbuf = (uint8_t *)calloc((size_t)stride * (size_t)ph, 1);
    if (!newbuf) return;

    if (win->pixels) {
        free(win->pixels);
    }
    win->pixels = newbuf;
    win->buf_w = pw;
    win->buf_h = ph;
    win->buf_stride = stride;
    win->has_painted = 0;
}

static uint32_t window_state_flags(MwfQzWindow *win);

@interface MwfQzContentView : NSView {
@public
    MwfQzWindow *qzWin;
}
@end

@implementation MwfQzContentView

- (BOOL)isFlipped {
    return YES;
}

- (BOOL)acceptsFirstResponder {
    return YES;
}

- (BOOL)acceptsFirstMouse:(NSEvent *)event {
    (void)event;
    return YES;
}

- (void)updateTrackingAreas {
    [super updateTrackingAreas];
    if (!qzWin || qzWin->destroyed) return;
    if (qzWin->tracking_area) {
        [self removeTrackingArea:qzWin->tracking_area];
        qzWin->tracking_area = nil;
    }
    NSTrackingAreaOptions opts = NSTrackingMouseEnteredAndExited |
                                 NSTrackingMouseMoved |
                                 NSTrackingActiveAlways |
                                 NSTrackingInVisibleRect;
    qzWin->tracking_area = [[NSTrackingArea alloc] initWithRect:self.bounds
                                                        options:opts
                                                          owner:self
                                                       userInfo:nil];
    [self addTrackingArea:qzWin->tracking_area];
}

- (void)emitPointerEvent:(MwfQzEventType)type event:(NSEvent *)event button:(uint32_t)btn state:(int32_t)st {
    if (!qzWin || qzWin->destroyed) return;
    NSPoint p = [self convertPoint:event.locationInWindow fromView:nil];
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = type;
    ev.state = st;
    ev.hwnd_id = qzWin->hwnd_id;
    ev.x = (int32_t)llround(p.x);
    ev.y = (int32_t)llround(p.y);
    ev.code = btn;
    ev.time_ms = now_ms();
    g_last_mod_flags = event.modifierFlags;
    g_last_mods = convert_mods(g_last_mod_flags);
    push_event(&ev);
}

- (void)mouseEntered:(NSEvent *)event {
    apply_cursor();
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_ENTER event:event button:0 state:0];
}

- (void)mouseExited:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_LEAVE event:event button:0 state:0];
}

- (void)mouseMoved:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_MOTION event:event button:0 state:0];
}

- (void)mouseDragged:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_MOTION event:event button:0 state:0];
}

- (void)rightMouseDragged:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_MOTION event:event button:0 state:0];
}

- (void)otherMouseDragged:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_MOTION event:event button:0 state:0];
}

- (void)mouseDown:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_BUTTON event:event button:1 state:1];
}

- (void)mouseUp:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_BUTTON event:event button:1 state:0];
}

- (void)rightMouseDown:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_BUTTON event:event button:2 state:1];
}

- (void)rightMouseUp:(NSEvent *)event {
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_BUTTON event:event button:2 state:0];
}

- (void)otherMouseDown:(NSEvent *)event {
    uint32_t btn = (event.buttonNumber == 2) ? 3 : (uint32_t)(event.buttonNumber + 1);
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_BUTTON event:event button:btn state:1];
}

- (void)otherMouseUp:(NSEvent *)event {
    uint32_t btn = (event.buttonNumber == 2) ? 3 : (uint32_t)(event.buttonNumber + 1);
    [self emitPointerEvent:MWF_QZ_EVENT_POINTER_BUTTON event:event button:btn state:0];
}

- (void)scrollWheel:(NSEvent *)event {
    if (!qzWin || qzWin->destroyed) return;
    NSPoint p = [self convertPoint:event.locationInWindow fromView:nil];
    double dy = event.scrollingDeltaY;
    double dx = event.scrollingDeltaX;
    double scale = event.hasPreciseScrollingDeltas ? 30.0 : 120.0;
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_POINTER_AXIS;
    ev.hwnd_id = qzWin->hwnd_id;
    ev.x = (int32_t)llround(p.x);
    ev.y = (int32_t)llround(p.y);
    ev.axis_v = (int32_t)llround(dy * scale);
    ev.axis_h = (int32_t)llround(-dx * scale);
    ev.time_ms = now_ms();
    push_event(&ev);
}

- (void)keyDown:(NSEvent *)event {
    if (!qzWin || qzWin->destroyed) return;
    g_last_mod_flags = event.modifierFlags;
    g_last_mods = convert_mods(g_last_mod_flags);
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_KEY;
    ev.state = 1 | ((int32_t)g_last_mods << 8);
    ev.hwnd_id = qzWin->hwnd_id;
    ev.code = event.keyCode;
    ev.utf32 = utf32_from_event(event);
    ev.time_ms = now_ms();
    push_event(&ev);
}

- (void)keyUp:(NSEvent *)event {
    if (!qzWin || qzWin->destroyed) return;
    g_last_mod_flags = event.modifierFlags;
    g_last_mods = convert_mods(g_last_mod_flags);
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_KEY;
    ev.state = 0 | ((int32_t)g_last_mods << 8);
    ev.hwnd_id = qzWin->hwnd_id;
    ev.code = event.keyCode;
    ev.utf32 = 0;
    ev.time_ms = now_ms();
    push_event(&ev);
}

- (void)flagsChanged:(NSEvent *)event {
    if (!qzWin || qzWin->destroyed) return;
    NSEventModifierFlags flags = event.modifierFlags;
    NSEventModifierFlags changed = flags ^ g_last_mod_flags;
    uint16_t kc = event.keyCode;
    int pressed = 0;
    if (changed & NSEventModifierFlagShift) pressed = (flags & NSEventModifierFlagShift) != 0;
    else if (changed & NSEventModifierFlagControl) pressed = (flags & NSEventModifierFlagControl) != 0;
    else if (changed & NSEventModifierFlagOption) pressed = (flags & NSEventModifierFlagOption) != 0;
    else if (changed & NSEventModifierFlagCommand) pressed = (flags & NSEventModifierFlagCommand) != 0;
    else if (changed & NSEventModifierFlagCapsLock) pressed = (flags & NSEventModifierFlagCapsLock) != 0;
    g_last_mod_flags = flags;
    g_last_mods = convert_mods(flags);
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_KEY;
    ev.state = (pressed ? 1 : 0) | ((int32_t)g_last_mods << 8);
    ev.hwnd_id = qzWin->hwnd_id;
    ev.code = kc;
    ev.utf32 = 0;
    ev.time_ms = now_ms();
    push_event(&ev);
}

static CGImageRef create_image_from_buffer(MwfQzWindow *win) {
    if (!win || win->destroyed || !win->pixels || win->buf_w < 1 || win->buf_h < 1) return NULL;
    size_t total = (size_t)win->buf_stride * (size_t)win->buf_h;
    CFDataRef data = CFDataCreate(NULL, win->pixels, (CFIndex)total);
    if (!data) return NULL;
    CGDataProviderRef provider = CGDataProviderCreateWithCFData(data);
    CFRelease(data);
    if (!provider) return NULL;
    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CGImageRef img = CGImageCreate(
        (size_t)win->buf_w,
        (size_t)win->buf_h,
        8,
        32,
        (size_t)win->buf_stride,
        cs,
        kCGBitmapByteOrder32Little | kCGImageAlphaNoneSkipFirst,
        provider,
        NULL,
        false,
        kCGRenderingIntentDefault
    );
    CGDataProviderRelease(provider);
    CGColorSpaceRelease(cs);
    return img;
}

- (BOOL)wantsUpdateLayer {
    return YES;
}

- (void)updateLayer {
    if (!qzWin || qzWin->destroyed || !qzWin->pixels || !qzWin->has_painted) return;
    CGImageRef img = create_image_from_buffer(qzWin);
    if (img) {
        self.layer.contentsScale = self.window ? self.window.backingScaleFactor : (qzWin->scale_120 / 120.0);
        self.layer.contentsGravity = kCAGravityResize;
        self.layer.magnificationFilter = kCAFilterNearest;
        self.layer.minificationFilter = kCAFilterNearest;
        self.layer.contents = (__bridge_transfer id)img;
    }
}

@end

@interface MwfQzNSWindow : NSWindow <NSWindowDelegate> {
@public
    MwfQzWindow *qzWin;
}
@end

@implementation MwfQzNSWindow

static uint32_t window_state_flags(MwfQzWindow *win) {
    uint32_t st = 0;
    if (!win || !win->nswin) return st;
    if ([win->nswin isKeyWindow]) st |= MWF_QZ_STATE_ACTIVATED;
    if ([win->nswin isZoomed]) st |= MWF_QZ_STATE_MAXIMIZED;
    if (win->nswin.styleMask & NSWindowStyleMaskFullScreen) st |= MWF_QZ_STATE_FULLSCREEN;
    return st;
}

- (BOOL)canBecomeKeyWindow {
    return !qzWin || !qzWin->is_popup;
}

- (BOOL)canBecomeMainWindow {
    return qzWin && !qzWin->is_popup;
}

- (void)windowDidResize:(NSNotification *)notification {
    (void)notification;
    if (!qzWin || qzWin->destroyed || qzWin->in_programmatic_resize) return;
    NSRect content = [self contentRectForFrameRect:self.frame];
    int nw = (int)llround(content.size.width);
    int nh = (int)llround(content.size.height);
    if (nw < 1) nw = 1;
    if (nh < 1) nh = 1;
    qzWin->width = nw;
    qzWin->height = nh;
    ensure_buffer(qzWin);

    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_CONFIGURE;
    ev.state = (int32_t)window_state_flags(qzWin);
    ev.hwnd_id = qzWin->hwnd_id;
    ev.x = nw;
    ev.y = nh;
    ev.time_ms = now_ms();
    push_event(&ev);
}

- (void)windowDidChangeBackingProperties:(NSNotification *)notification {
    (void)notification;
    if (!qzWin || qzWin->destroyed) return;
    double scale = self.backingScaleFactor;
    if (scale < 1.0) scale = 1.0;
    uint32_t newScale120 = (uint32_t)llround(scale * 120.0);
    if (newScale120 != qzWin->scale_120) {
        qzWin->scale_120 = newScale120;
        ensure_buffer(qzWin);
        MwfQzEvent ev;
        memset(&ev, 0, sizeof(ev));
        ev.type = MWF_QZ_EVENT_SCALE;
        ev.state = (int32_t)newScale120;
        ev.hwnd_id = qzWin->hwnd_id;
        ev.time_ms = now_ms();
        push_event(&ev);
    }
}

- (BOOL)windowShouldClose:(NSWindow *)sender {
    (void)sender;
    if (!qzWin || qzWin->destroyed) return NO;
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_CLOSE;
    ev.hwnd_id = qzWin->hwnd_id;
    ev.time_ms = now_ms();
    push_event(&ev);
    return NO; /* Managed side decides whether to close/hide/cancel */
}

- (void)windowDidBecomeKey:(NSNotification *)notification {
    (void)notification;
    if (!qzWin || qzWin->destroyed) return;
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_FOCUS_IN;
    ev.hwnd_id = qzWin->hwnd_id;
    ev.time_ms = now_ms();
    push_event(&ev);
}

- (void)windowDidResignKey:(NSNotification *)notification {
    (void)notification;
    if (!qzWin || qzWin->destroyed) return;
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = qzWin->is_popup ? MWF_QZ_EVENT_POPUP_DONE : MWF_QZ_EVENT_FOCUS_OUT;
    ev.hwnd_id = qzWin->hwnd_id;
    ev.time_ms = now_ms();
    push_event(&ev);
}

@end

int mwf_qz_init(void) {
    if (g_initialized) return g_active;
    g_initialized = 1;
    @autoreleasepool {
        g_windows = [[NSMutableDictionary alloc] init];
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        [NSApp finishLaunching];
        [NSApp activateIgnoringOtherApps:YES];
        g_active = 1;
    }
    return g_active;
}

void mwf_qz_shutdown(void) {
    g_active = 0;
    g_initialized = 0;
}

int mwf_qz_is_active(void) {
    return g_active;
}

void mwf_qz_wakeup(void) {
    if (!g_active) return;
    if (__sync_lock_test_and_set(&g_wakeup_pending, 1)) return;
    @autoreleasepool {
        NSEvent *ev = [NSEvent otherEventWithType:NSEventTypeApplicationDefined
                                         location:NSZeroPoint
                                    modifierFlags:0
                                        timestamp:0
                                     windowNumber:0
                                          context:nil
                                          subtype:0
                                            data1:0
                                            data2:0];
        [NSApp postEvent:ev atStart:NO];
    }
}

int mwf_qz_poll_events(int timeout_ms, MwfQzEvent *out_events, int max_events) {
    if (!g_active || !out_events || max_events <= 0) return 0;
    __sync_lock_release(&g_wakeup_pending);
    if (getenv("MWF_QZ_DEBUG")) { static int pc=0; if (pc++ < 5) fprintf(stderr, "[MWF_QZ] poll_events#%d timeout=%d\n", pc, timeout_ms); }
    int has_queued = 0;
    pthread_mutex_lock(&g_eq_lock);
    has_queued = (g_eq_head != g_eq_tail);
    pthread_mutex_unlock(&g_eq_lock);

    @autoreleasepool {
        NSDate *limit;
        if (timeout_ms <= 0 || has_queued) {
            limit = [NSDate distantPast];
        } else {
            limit = [NSDate dateWithTimeIntervalSinceNow:(double)timeout_ms / 1000.0];
        }

        int pumped = 0;
        NSEvent *ev = [NSApp nextEventMatchingMask:NSEventMaskAny
                                         untilDate:limit
                                            inMode:NSDefaultRunLoopMode
                                           dequeue:YES];
        while (ev != nil) {
            pumped = 1;
            if (ev.type != NSEventTypeApplicationDefined) {
                [NSApp sendEvent:ev];
            }
            ev = [NSApp nextEventMatchingMask:NSEventMaskAny
                                    untilDate:[NSDate distantPast]
                                       inMode:NSDefaultRunLoopMode
                                      dequeue:YES];
        }
        if (pumped) {
            [NSApp updateWindows];
        }
    }

    int count = 0;
    pthread_mutex_lock(&g_eq_lock);
    while (count < max_events && g_eq_head != g_eq_tail) {
        out_events[count++] = g_event_queue[g_eq_head];
        g_eq_head = (g_eq_head + 1) % EVENT_QUEUE_CAP;
    }
    pthread_mutex_unlock(&g_eq_lock);
    return count;
}

void mwf_qz_get_screen_size(int *out_w, int *out_h) {
    @autoreleasepool {
        NSScreen *s = [NSScreen mainScreen] ?: [NSScreen screens].firstObject;
        if (s) {
            if (out_w) *out_w = (int)llround(s.frame.size.width);
            if (out_h) *out_h = (int)llround(s.frame.size.height);
        } else {
            if (out_w) *out_w = 1920;
            if (out_h) *out_h = 1080;
        }
    }
}

static NSPoint cocoa_origin_for_top_left(int x, int y, int w, int h, MwfQzWindow *parent, int is_popup) {
    (void)w;
    if (is_popup && parent && parent->nswin) {
        NSRect pContent = [parent->nswin contentRectForFrameRect:parent->nswin.frame];
        CGFloat sx = pContent.origin.x + x;
        CGFloat sy = pContent.origin.y + pContent.size.height - y - h;
        return NSMakePoint(sx, sy);
    }
    CGFloat sh = primary_screen_height();
    return NSMakePoint(x, sh - y - h);
}

MwfQzWindow *mwf_qz_window_create(
    uint64_t hwnd_id,
    int x,
    int y,
    int width,
    int height,
    int is_popup,
    MwfQzWindow *parent_win,
    int popup_x,
    int popup_y,
    int has_decorations,
    int can_resize)
{
    if (!g_active) mwf_qz_init();
    if (width < 1) width = 1;
    if (height < 1) height = 1;

    MwfQzWindow *win = (MwfQzWindow *)calloc(1, sizeof(MwfQzWindow));
    if (!win) return NULL;
    win->hwnd_id = hwnd_id;
    win->is_popup = is_popup;
    win->width = width;
    win->height = height;
    win->parent = parent_win;
    win->has_decorations = has_decorations;

    @autoreleasepool {
        NSWindowStyleMask mask = NSWindowStyleMaskBorderless;
        if (!is_popup && has_decorations) {
            mask = NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable;
            if (can_resize) mask |= NSWindowStyleMaskResizable;
        }
        int px = is_popup ? popup_x : x;
        int py = is_popup ? popup_y : y;
        NSPoint origin = cocoa_origin_for_top_left(px, py, width, height, parent_win, is_popup);
        NSRect contentRect = NSMakeRect(origin.x, origin.y, width, height);

        MwfQzNSWindow *nswin = [[MwfQzNSWindow alloc] initWithContentRect:contentRect
                                                                styleMask:mask
                                                                  backing:NSBackingStoreBuffered
                                                                    defer:NO];
        nswin->qzWin = win;
        nswin.delegate = nswin;
        nswin.releasedWhenClosed = NO;
        nswin.acceptsMouseMovedEvents = YES;
        if (is_popup) {
            nswin.level = NSPopUpMenuWindowLevel;
            nswin.hasShadow = YES;
        }

        MwfQzContentView *view = [[MwfQzContentView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        view->qzWin = win;
        view.wantsLayer = YES;
        view.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
        nswin.contentView = view;

        double scale = nswin.backingScaleFactor;
        if (scale < 1.0) scale = 1.0;
        win->scale_120 = (uint32_t)llround(scale * 120.0);
        win->nswin = nswin;
        win->view = view;
        ensure_buffer(win);

        if (g_windows) {
            g_windows[@(hwnd_id)] = [NSValue valueWithPointer:win];
        }
        if (getenv("MWF_QZ_DEBUG")) fprintf(stderr, "[MWF_QZ] create hwnd=%llu %dx%d popup=%d\n", (unsigned long long)hwnd_id, width, height, is_popup);
    }
    return win;
}

void mwf_qz_window_destroy(MwfQzWindow *win) {
    if (!win || win->destroyed) return;
    win->destroyed = 1;
    @autoreleasepool {
        if (g_windows) {
            [g_windows removeObjectForKey:@(win->hwnd_id)];
        }
        if (win->nswin) {
            win->nswin->qzWin = NULL;
            win->nswin.delegate = nil;
            if (win->parent && win->parent->nswin) {
                [win->parent->nswin removeChildWindow:win->nswin];
            }
            if (win->view) {
                win->view->qzWin = NULL;
                if (win->tracking_area) {
                    [win->view removeTrackingArea:win->tracking_area];
                    win->tracking_area = nil;
                }
            }
            [win->nswin orderOut:nil];
            [win->nswin close];
            win->nswin = nil;
            win->view = nil;
        }
    }
    free(win->pixels);
    win->pixels = NULL;
    free(win);
}

void mwf_qz_window_set_visible(MwfQzWindow *win, int visible) {
    if (!win || win->destroyed || !win->nswin) return;
    if (getenv("MWF_QZ_DEBUG")) fprintf(stderr, "[MWF_QZ] set_visible hwnd=%llu vis=%d\n", (unsigned long long)win->hwnd_id, visible);
    win->visible = visible ? 1 : 0;
    @autoreleasepool {
        if (visible) {
            if (win->is_popup) {
                if (win->parent && win->parent->nswin) {
                    [win->parent->nswin addChildWindow:win->nswin ordered:NSWindowAbove];
                }
                [win->nswin orderFrontRegardless];
            } else {
                [win->nswin makeKeyAndOrderFront:nil];
                [win->nswin makeFirstResponder:win->view];
            }
        } else {
            if (win->parent && win->parent->nswin) {
                [win->parent->nswin removeChildWindow:win->nswin];
            }
            [win->nswin orderOut:nil];
        }
    }
}

void mwf_qz_window_set_title(MwfQzWindow *win, const char *title) {
    if (!win || win->destroyed || !win->nswin) return;
    @autoreleasepool {
        NSString *s = title ? [NSString stringWithUTF8String:title] : @"";
        win->nswin.title = s ?: @"";
    }
}

void mwf_qz_window_set_min_max(MwfQzWindow *win, int min_w, int min_h, int max_w, int max_h) {
    if (!win || win->destroyed || !win->nswin) return;
    @autoreleasepool {
        if (min_w > 0 && min_h > 0) {
            win->nswin.contentMinSize = NSMakeSize(min_w, min_h);
        }
        if (max_w > 0 && max_h > 0) {
            win->nswin.contentMaxSize = NSMakeSize(max_w, max_h);
        } else {
            win->nswin.contentMaxSize = NSMakeSize(FLT_MAX, FLT_MAX);
        }
    }
}

void mwf_qz_window_set_state(MwfQzWindow *win, int state) {
    if (!win || win->destroyed || !win->nswin) return;
    @autoreleasepool {
        if (state == 1) {
            [win->nswin miniaturize:nil];
        } else if (state == 2) {
            if ([win->nswin isMiniaturized]) [win->nswin deminiaturize:nil];
            if (![win->nswin isZoomed]) [win->nswin zoom:nil];
        } else {
            if ([win->nswin isMiniaturized]) [win->nswin deminiaturize:nil];
            if ([win->nswin isZoomed]) [win->nswin zoom:nil];
        }
    }
}

void mwf_qz_window_resize(MwfQzWindow *win, int width, int height) {
    if (!win || win->destroyed || !win->nswin) return;
    if (width < 1) width = 1;
    if (height < 1) height = 1;
    if (win->width == width && win->height == height) return;
    win->width = width;
    win->height = height;
    @autoreleasepool {
        NSRect oldFrame = win->nswin.frame;
        NSRect newFrame = [win->nswin frameRectForContentRect:NSMakeRect(0, 0, width, height)];
        newFrame.origin.x = oldFrame.origin.x;
        newFrame.origin.y = oldFrame.origin.y + oldFrame.size.height - newFrame.size.height;
        win->in_programmatic_resize = 1;
        [win->nswin setFrame:newFrame display:NO];
        win->in_programmatic_resize = 0;
        ensure_buffer(win);
    }
}

void mwf_qz_window_move(MwfQzWindow *win, int x, int y) {
    if (!win || win->destroyed || !win->nswin) return;
    @autoreleasepool {
        NSPoint origin = cocoa_origin_for_top_left(x, y, win->width, win->height, win->parent, win->is_popup);
        [win->nswin setFrameOrigin:origin];
    }
}

void mwf_qz_window_get_pos(MwfQzWindow *win, int *out_x, int *out_y) {
    if (!win || win->destroyed || !win->nswin) {
        if (out_x) *out_x = 0;
        if (out_y) *out_y = 0;
        return;
    }
    @autoreleasepool {
        NSRect content = [win->nswin contentRectForFrameRect:win->nswin.frame];
        CGFloat sh = primary_screen_height();
        if (out_x) *out_x = (int)llround(content.origin.x);
        if (out_y) *out_y = (int)llround(sh - content.origin.y - content.size.height);
    }
}

void *mwf_qz_window_get_buffer(MwfQzWindow *win, int *out_w, int *out_h, int *out_stride) {
    if (!win || win->destroyed) return NULL;
    if (getenv("MWF_QZ_DEBUG")) { static int bc=0; if (bc++ < 10) fprintf(stderr, "[MWF_QZ] get_buffer#%d hwnd=%llu\n", bc, (unsigned long long)win->hwnd_id); }
    ensure_buffer(win);
    if (out_w) *out_w = win->buf_w;
    if (out_h) *out_h = win->buf_h;
    if (out_stride) *out_stride = win->buf_stride;
    return win->pixels;
}

void mwf_qz_window_present(MwfQzWindow *win, int x, int y, int w, int h) {
    if (!win || win->destroyed || !win->view) return;
    if (getenv("MWF_QZ_DEBUG")) {
        static int pcnt = 0;
        if (pcnt++ < 15 && win->pixels && win->buf_w > 0 && win->buf_h > 0) {
            uint32_t *px = (uint32_t *)win->pixels;
            int bw = win->buf_w, bh = win->buf_h;
            uint32_t top = px[10 * bw + 10];
            uint32_t mid = px[(bh / 2) * bw + (bw / 2)];
            uint32_t bot = px[(bh - 10) * bw + 10];
            int nz = 0;
            for (int i = 0; i < bw * bh; i++) if ((px[i] & 0x00FFFFFF) != 0) nz++;
            fprintf(stderr, "[MWF_QZ] present#%d hwnd=%llu logical=%dx%d buf=%dx%d scale120=%u dmg=(%d,%d,%d,%d) nz=%d top=0x%08x mid=0x%08x bot=0x%08x\n",
                pcnt, (unsigned long long)win->hwnd_id, win->width, win->height, bw, bh, win->scale_120, x, y, w, h, nz, top, mid, bot);
        }
    }
    (void)x; (void)y; (void)w; (void)h;
    @autoreleasepool {
        if (!win->view.layer) {
            win->view.wantsLayer = YES;
        }
        win->has_painted = 1;
        CGImageRef img = create_image_from_buffer(win);
        if (img) {
            [CATransaction begin];
            [CATransaction setDisableActions:YES];
            win->view.layer.contentsScale = win->nswin ? win->nswin.backingScaleFactor : 1.0;
            win->view.layer.contentsGravity = kCAGravityResize;
            win->view.layer.magnificationFilter = kCAFilterNearest;
            win->view.layer.minificationFilter = kCAFilterNearest;
            win->view.layer.contents = (__bridge_transfer id)img;
            [CATransaction commit];
            [CATransaction flush];
        }
    }
}

int mwf_qz_window_get_size(MwfQzWindow *win, int *out_w, int *out_h) {
    if (!win || win->destroyed) return 0;
    if (out_w) *out_w = win->width;
    if (out_h) *out_h = win->height;
    return 1;
}

uint32_t mwf_qz_window_get_scale_120(MwfQzWindow *win) {
    if (!win || win->destroyed) return 120;
    return win->scale_120 ? win->scale_120 : 120;
}

void mwf_qz_window_set_parent(MwfQzWindow *win, MwfQzWindow *parent_win) {
    if (!win || win->destroyed) return;
    win->parent = parent_win;
}

void mwf_qz_window_set_popup_pos(MwfQzWindow *win, MwfQzWindow *parent_win, int popup_x, int popup_y) {
    if (!win || win->destroyed || !win->nswin) return;
    win->parent = parent_win;
    @autoreleasepool {
        NSPoint origin = cocoa_origin_for_top_left(popup_x, popup_y, win->width, win->height, parent_win, 1);
        [win->nswin setFrameOrigin:origin];
    }
}

void mwf_qz_window_activate(MwfQzWindow *win) {
    if (!win || win->destroyed || !win->nswin) return;
    @autoreleasepool {
        [NSApp activateIgnoringOtherApps:YES];
        [win->nswin makeKeyAndOrderFront:nil];
        [win->nswin makeFirstResponder:win->view];
    }
}

void mwf_qz_set_cursor(int shape_id) {
    g_cursor_shape = shape_id;
    @autoreleasepool {
        apply_cursor();
    }
}

void mwf_qz_set_pointer_hidden(int hidden) {
    g_cursor_hidden = hidden ? 1 : 0;
    @autoreleasepool {
        apply_cursor();
    }
}

void mwf_qz_clipboard_set_text(const char *utf8) {
    @autoreleasepool {
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        [pb clearContents];
        NSString *s = utf8 ? [NSString stringWithUTF8String:utf8] : @"";
        [pb setString:(s ?: @"") forType:NSPasteboardTypeString];
    }
}

int mwf_qz_clipboard_get_text(char *out_buf, int max_len) {
    if (!out_buf || max_len <= 0) return 0;
    @autoreleasepool {
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        NSString *s = [pb stringForType:NSPasteboardTypeString];
        if (!s) return 0;
        const char *utf8 = [s UTF8String];
        if (!utf8) return 0;
        int len = (int)strlen(utf8);
        if (len >= max_len) len = max_len - 1;
        memcpy(out_buf, utf8, (size_t)len);
        out_buf[len] = '\0';
        return len;
    }
}

/* ---- Native macOS Global Menu Bar (NSApp.mainMenu) ---- */

static MwfQzMenuOpenCallback g_menu_open_cb = NULL;

@interface MwfQzMenuHandler : NSObject <NSMenuDelegate>
@end

@implementation MwfQzMenuHandler

- (void)onQuitClicked:(id)sender {
    (void)sender;
    NSWindow *w = [NSApp mainWindow] ?: [NSApp keyWindow];
    if (w && [w isKindOfClass:[MwfQzNSWindow class]]) {
        MwfQzNSWindow *qw = (MwfQzNSWindow *)w;
        if (qw->qzWin && !qw->qzWin->destroyed) {
            MwfQzEvent ev;
            memset(&ev, 0, sizeof(ev));
            ev.type = MWF_QZ_EVENT_CLOSE;
            ev.hwnd_id = qw->qzWin->hwnd_id;
            ev.time_ms = now_ms();
            push_event(&ev);
            return;
        }
    }
    [NSApp terminate:nil];
}

- (void)onMenuItemClicked:(id)sender {
    if (![sender isKindOfClass:[NSMenuItem class]]) return;
    NSMenuItem *mi = (NSMenuItem *)sender;
    uint32_t itemId = (uint32_t)mi.tag;
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_MENU_CLICK;
    ev.code = itemId;
    ev.time_ms = now_ms();
    push_event(&ev);
}

- (void)menuNeedsUpdate:(NSMenu *)menu {
    if (!g_menu_open_cb || !menu) return;
    NSNumber *tagObj = [menu.supermenu itemAtIndex:[menu.supermenu indexOfItemWithSubmenu:menu]].representedObject;
    if (tagObj) {
        g_menu_open_cb((uint32_t)tagObj.unsignedIntValue);
    }
}

@end

static MwfQzMenuHandler *g_menu_handler = nil;

static MwfQzMenuHandler *ensure_menu_handler(void) {
    if (!g_menu_handler) {
        g_menu_handler = [[MwfQzMenuHandler alloc] init];
    }
    return g_menu_handler;
}

static NSString *strip_mnemonic(const char *utf8) {
    if (!utf8) return @"";
    size_t len = strlen(utf8);
    char *buf = (char *)malloc(len + 1);
    if (!buf) return @"";
    size_t j = 0;
    for (size_t i = 0; i < len; i++) {
        if (utf8[i] == '&') {
            if (i + 1 < len && utf8[i + 1] == '&') {
                buf[j++] = '&';
                i++;
            }
            continue;
        }
        buf[j++] = utf8[i];
    }
    buf[j] = '\0';
    NSString *res = [NSString stringWithUTF8String:buf] ?: @"";
    free(buf);
    return res;
}

void mwf_qz_menu_set_open_callback(MwfQzMenuOpenCallback cb) {
    g_menu_open_cb = cb;
}

void mwf_qz_menu_clear(const char *app_name) {
    if (!g_active) mwf_qz_init();
    @autoreleasepool {
        NSMenu *mainMenu = [[NSMenu alloc] initWithTitle:@"MainMenu"];
        NSString *name = (app_name && app_name[0]) ? [NSString stringWithUTF8String:app_name] : @"EmuHawk";

        /* Standard macOS Application menu at index 0 */
        NSMenuItem *appItem = [[NSMenuItem alloc] initWithTitle:name action:nil keyEquivalent:@""];
        NSMenu *appMenu = [[NSMenu alloc] initWithTitle:name];
        [appMenu addItemWithTitle:[NSString stringWithFormat:@"Hide %@", name]
                           action:@selector(hide:)
                    keyEquivalent:@"h"];
        NSMenuItem *hideOthers = [appMenu addItemWithTitle:@"Hide Others"
                                                    action:@selector(hideOtherApplications:)
                                             keyEquivalent:@"h"];
        hideOthers.keyEquivalentModifierMask = NSEventModifierFlagOption | NSEventModifierFlagCommand;
        [appMenu addItemWithTitle:@"Show All"
                           action:@selector(unhideAllApplications:)
                    keyEquivalent:@""];
        [appMenu addItem:[NSMenuItem separatorItem]];
        NSMenuItem *quitItem = [appMenu addItemWithTitle:[NSString stringWithFormat:@"Quit %@", name]
                                                  action:@selector(onQuitClicked:)
                                           keyEquivalent:@"q"];
        quitItem.target = ensure_menu_handler();
        appItem.submenu = appMenu;
        [mainMenu addItem:appItem];

        [NSApp setMainMenu:mainMenu];
    }
}

void *mwf_qz_menu_add_top(const char *title, uint32_t item_id) {
    if (!g_active) return NULL;
    @autoreleasepool {
        NSMenu *mainMenu = [NSApp mainMenu];
        if (!mainMenu) {
            mwf_qz_menu_clear("EmuHawk");
            mainMenu = [NSApp mainMenu];
        }
        NSString *t = strip_mnemonic(title);
        NSMenuItem *topItem = [[NSMenuItem alloc] initWithTitle:t action:nil keyEquivalent:@""];
        topItem.tag = (NSInteger)item_id;
        topItem.representedObject = @(item_id);

        NSMenu *sub = [[NSMenu alloc] initWithTitle:t];
        sub.autoenablesItems = NO;
        sub.delegate = ensure_menu_handler();
        topItem.submenu = sub;
        [mainMenu addItem:topItem];
        return (__bridge void *)sub;
    }
}

void *mwf_qz_menu_add_item(
    void *parent_menu,
    const char *title,
    const char *key_equiv,
    uint32_t key_mods,
    uint32_t item_id,
    int enabled,
    int checked,
    int is_separator,
    int has_submenu)
{
    if (!parent_menu) return NULL;
    @autoreleasepool {
        NSMenu *parent = (__bridge NSMenu *)parent_menu;
        if (is_separator) {
            [parent addItem:[NSMenuItem separatorItem]];
            return NULL;
        }
        NSString *t = strip_mnemonic(title);
        NSString *ke = (key_equiv && key_equiv[0]) ? [NSString stringWithUTF8String:key_equiv] : @"";
        NSMenuItem *mi = [[NSMenuItem alloc] initWithTitle:t
                                                    action:has_submenu ? nil : @selector(onMenuItemClicked:)
                                             keyEquivalent:ke ?: @""];
        if (!has_submenu) {
            mi.target = ensure_menu_handler();
        }
        if (ke.length > 0) {
            NSEventModifierFlags mask = 0;
            if (key_mods & MWF_QZ_MOD_SHIFT) mask |= NSEventModifierFlagShift;
            if (key_mods & MWF_QZ_MOD_CTRL)  mask |= NSEventModifierFlagControl;
            if (key_mods & MWF_QZ_MOD_ALT)   mask |= NSEventModifierFlagOption;
            if (key_mods & MWF_QZ_MOD_SUPER) mask |= NSEventModifierFlagCommand;
            mi.keyEquivalentModifierMask = mask;
        }
        mi.tag = (NSInteger)item_id;
        mi.representedObject = @(item_id);
        mi.enabled = enabled ? YES : NO;
        mi.state = checked ? NSControlStateValueOn : NSControlStateValueOff;

        NSMenu *childSub = nil;
        if (has_submenu) {
            childSub = [[NSMenu alloc] initWithTitle:t];
            childSub.autoenablesItems = NO;
            childSub.delegate = ensure_menu_handler();
            mi.submenu = childSub;
        }
        [parent addItem:mi];
        return (__bridge void *)childSub;
    }
}

void mwf_qz_menu_clear_children(void *submenu) {
    if (!submenu) return;
    @autoreleasepool {
        NSMenu *m = (__bridge NSMenu *)submenu;
        [m removeAllItems];
    }
}

/* ---- Native macOS NSOpenPanel / NSSavePanel File & Folder Picker ---- */

#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>

static NSArray<UTType *> *uttypes_for_pattern(NSString *pattern) {
    if (!pattern || pattern.length == 0) return nil;
    NSArray<NSString *> *parts = [pattern componentsSeparatedByString:@";"];
    NSMutableArray<UTType *> *types = [NSMutableArray array];
    for (NSString *raw in parts) {
        NSString *p = [raw stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
        if (p.length == 0) continue;
        if ([p isEqualToString:@"*"] || [p isEqualToString:@"*.*"]) {
            return nil; /* Allow all files */
        }
        if ([p hasPrefix:@"*."]) {
            NSString *ext = [p substringFromIndex:2];
            if (ext.length > 0 && [ext rangeOfCharacterFromSet:[NSCharacterSet characterSetWithCharactersInString:@"*?[]"]].location == NSNotFound) {
                UTType *ut = [UTType typeWithFilenameExtension:ext];
                if (ut) [types addObject:ut];
            }
        }
    }
    return types.count > 0 ? types : nil;
}

@interface MwfQzFilterAccessory : NSObject {
@public
    __weak NSSavePanel *panel;
    NSArray<NSString *> *patterns;
    NSPopUpButton *popup;
    NSButton *checkbox;
}
@end

@implementation MwfQzFilterAccessory
- (void)onFilterChanged:(id)sender {
    (void)sender;
    if (!panel || !popup || !patterns) return;
    NSInteger idx = popup.indexOfSelectedItem;
    if (idx < 0 || idx >= (NSInteger)patterns.count) return;
    NSArray<UTType *> *types = uttypes_for_pattern(patterns[(NSUInteger)idx]);
    if (types) {
        panel.allowedContentTypes = types;
    } else {
        panel.allowedContentTypes = @[];
    }
}
@end

int mwf_qz_file_dialog(
    int is_save,
    int is_directory,
    int allow_multiple,
    const char *title,
    const char *initial_dir,
    const char *initial_filename,
    const char *filters,
    int filter_index,
    const char *checkbox_label,
    int *io_checkbox,
    char *out_paths,
    int out_paths_max,
    int *out_filter_index)
{
    if (!g_active) mwf_qz_init();
    if (!out_paths || out_paths_max <= 1) return -1;
    out_paths[0] = '\0';

    @autoreleasepool {
        NSSavePanel *panel = nil;
        if (is_save && !is_directory) {
            panel = [NSSavePanel savePanel];
        } else {
            NSOpenPanel *op = [NSOpenPanel openPanel];
            op.canChooseDirectories = is_directory ? YES : NO;
            op.canChooseFiles = is_directory ? NO : YES;
            op.allowsMultipleSelection = (!is_directory && allow_multiple) ? YES : NO;
            panel = op;
        }

        panel.canCreateDirectories = YES;
        panel.allowsOtherFileTypes = YES;

        if (title && title[0]) {
            NSString *t = [NSString stringWithUTF8String:title];
            if (t) {
                panel.title = t;
                if (is_directory) panel.message = t;
            }
        }

        if (initial_dir && initial_dir[0]) {
            NSString *dirStr = [NSString stringWithUTF8String:initial_dir];
            if (dirStr && [[NSFileManager defaultManager] fileExistsAtPath:dirStr]) {
                panel.directoryURL = [NSURL fileURLWithPath:dirStr isDirectory:YES];
            }
        }

        if (is_save && initial_filename && initial_filename[0]) {
            NSString *fn = [NSString stringWithUTF8String:initial_filename];
            if (fn) panel.nameFieldStringValue = [fn lastPathComponent];
        }

        /* Parse WinForms filter string: "Label|*.a;*.b|All files|*.*" */
        NSMutableArray<NSString *> *labels = [NSMutableArray array];
        NSMutableArray<NSString *> *patterns = [NSMutableArray array];
        if (!is_directory && filters && filters[0]) {
            NSString *fstr = [NSString stringWithUTF8String:filters];
            if (fstr) {
                NSArray<NSString *> *parts = [fstr componentsSeparatedByString:@"|"];
                for (NSUInteger i = 0; i + 1 < parts.count; i += 2) {
                    [labels addObject:parts[i]];
                    [patterns addObject:parts[i + 1]];
                }
            }
        }

        MwfQzFilterAccessory *acc = [[MwfQzFilterAccessory alloc] init];
        acc->panel = panel;
        acc->patterns = patterns;

        BOOL hasFilters = labels.count > 0;
        BOOL hasCheckbox = (checkbox_label && checkbox_label[0] != '\0');

        if (hasFilters || hasCheckbox) {
            CGFloat accH = (hasFilters ? 32.0 : 0.0) + (hasCheckbox ? 26.0 : 0.0) + 12.0;
            NSView *container = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, 420, accH)];
            CGFloat y = 6.0;

            if (hasCheckbox) {
                NSString *cbTitle = [NSString stringWithUTF8String:checkbox_label] ?: @"";
                NSButton *cb = [NSButton checkboxWithTitle:cbTitle target:nil action:nil];
                cb.frame = NSMakeRect(8, y, 404, 22);
                cb.state = (io_checkbox && *io_checkbox) ? NSControlStateValueOn : NSControlStateValueOff;
                [container addSubview:cb];
                acc->checkbox = cb;
                y += 26.0;
            }

            if (hasFilters) {
                NSTextField *lbl = [NSTextField labelWithString:@"Format:"];
                lbl.frame = NSMakeRect(8, y + 4, 56, 20);
                [container addSubview:lbl];

                NSPopUpButton *pop = [[NSPopUpButton alloc] initWithFrame:NSMakeRect(66, y, 346, 26) pullsDown:NO];
                for (NSString *l in labels) {
                    [pop addItemWithTitle:l];
                }
                NSInteger sel = (filter_index >= 1 && filter_index <= (int)labels.count) ? (filter_index - 1) : 0;
                [pop selectItemAtIndex:sel];
                pop.target = acc;
                pop.action = @selector(onFilterChanged:);
                [container addSubview:pop];
                acc->popup = pop;
                [acc onFilterChanged:pop];
            }

            panel.accessoryView = container;
            if (!is_save && [panel isKindOfClass:[NSOpenPanel class]]) {
                ((NSOpenPanel *)panel).accessoryViewDisclosed = YES;
            }
        }

        [NSApp activateIgnoringOtherApps:YES];
        NSModalResponse resp = [panel runModal];
        if (resp != NSModalResponseOK) {
            return 0;
        }

        if (io_checkbox && acc->checkbox) {
            *io_checkbox = (acc->checkbox.state == NSControlStateValueOn) ? 1 : 0;
        }
        if (out_filter_index) {
            *out_filter_index = acc->popup ? (int)(acc->popup.indexOfSelectedItem + 1) : 0;
        }

        NSMutableArray<NSString *> *paths = [NSMutableArray array];
        if (!is_save && [panel isKindOfClass:[NSOpenPanel class]]) {
            for (NSURL *url in ((NSOpenPanel *)panel).URLs) {
                if (url.path) [paths addObject:url.path];
            }
        } else if (panel.URL && panel.URL.path) {
            [paths addObject:panel.URL.path];
        }

        NSString *joined = [paths componentsJoinedByString:@"\n"];
        const char *utf8 = [joined UTF8String];
        if (!utf8 || utf8[0] == '\0') return 0;
        size_t len = strlen(utf8);
        if (len >= (size_t)out_paths_max) len = (size_t)out_paths_max - 1;
        memcpy(out_paths, utf8, len);
        out_paths[len] = '\0';
        return 1;
    }
}

/* ---- Native macOS OpenGL (NSOpenGLContext + child NSView) Bridge ---- */

#include <dlfcn.h>
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"

#define MAX_CTRL_GEOM 4096
#define MAX_GL_SUBVIEWS 32

typedef struct {
    uint64_t control_id;
    uint64_t toplevel_id;
    int x, y, w, h;
    int visible;
    int used;
} CtrlGeomEntry;

static CtrlGeomEntry g_ctrl_geom[MAX_CTRL_GEOM];
static pthread_mutex_t g_geom_lock = PTHREAD_MUTEX_INITIALIZER;

@interface MwfQzGLView : NSView
@end

@implementation MwfQzGLView
- (NSView *)hitTest:(NSPoint)point {
    (void)point;
    /* Let all mouse clicks/moves pass through to MwfQzContentView -> WinForms */
    return nil;
}
- (BOOL)isOpaque {
    return YES;
}
@end

struct MwfQzGLContext {
    uint64_t toplevel_id;
    uint64_t control_id;
    NSOpenGLContext *gl_ctx;
    MwfQzGLView *gl_view;
    int vsync_interval;
    int active;
};

static MwfQzGLContext *g_gl_subviews[MAX_GL_SUBVIEWS];

static MwfQzWindow *find_window_by_id(uint64_t hwnd_id) {
    if (!g_windows) return NULL;
    NSValue *val = g_windows[@(hwnd_id)];
    return val ? (MwfQzWindow *)val.pointerValue : NULL;
}

static void attach_gl_view_if_needed(MwfQzGLContext *ctx, uint64_t toplevel_id, int x, int y, int w, int h, int visible) {
    if (!ctx || !ctx->active || !ctx->gl_view) return;
    if (toplevel_id == 0) return;
    MwfQzWindow *top = find_window_by_id(toplevel_id);
    if (!top || top->destroyed || !top->view) return;
    @autoreleasepool {
        if (w < 1) w = 1;
        if (h < 1) h = 1;
        ctx->toplevel_id = toplevel_id;
        ctx->gl_view.frame = NSMakeRect(x, y, w, h);
        ctx->gl_view.hidden = visible ? NO : YES;
        if (ctx->gl_view.superview != top->view) {
            [ctx->gl_view removeFromSuperview];
            [top->view addSubview:ctx->gl_view];
            [ctx->gl_ctx setView:ctx->gl_view];
            GLint v = ctx->vsync_interval ? 1 : 0;
            [ctx->gl_ctx setValues:&v forParameter:NSOpenGLContextParameterSwapInterval];
        }
        [ctx->gl_ctx update];
    }
}

static void update_gl_subview_bounds(uint64_t control_id, uint64_t toplevel_id, int x, int y, int w, int h, int visible) {
    for (int i = 0; i < MAX_GL_SUBVIEWS; i++) {
        MwfQzGLContext *ctx = g_gl_subviews[i];
        if (!ctx || !ctx->active || ctx->control_id != control_id || !ctx->gl_view) continue;
        attach_gl_view_if_needed(ctx, toplevel_id, x, y, w, h, visible);
    }
}

void mwf_qz_register_control_geometry(uint64_t control_hwnd_id, uint64_t toplevel_hwnd_id, int x, int y, int w, int h, int visible) {
    pthread_mutex_lock(&g_geom_lock);
    int slot = -1;
    for (int i = 0; i < MAX_CTRL_GEOM; i++) {
        if (g_ctrl_geom[i].used && g_ctrl_geom[i].control_id == control_hwnd_id) {
            slot = i;
            break;
        }
        if (!g_ctrl_geom[i].used && slot < 0) slot = i;
    }
    if (slot >= 0) {
        g_ctrl_geom[slot].control_id = control_hwnd_id;
        g_ctrl_geom[slot].toplevel_id = toplevel_hwnd_id;
        g_ctrl_geom[slot].x = x;
        g_ctrl_geom[slot].y = y;
        g_ctrl_geom[slot].w = w;
        g_ctrl_geom[slot].h = h;
        g_ctrl_geom[slot].visible = visible;
        g_ctrl_geom[slot].used = 1;
    }
    pthread_mutex_unlock(&g_geom_lock);
    update_gl_subview_bounds(control_hwnd_id, toplevel_hwnd_id, x, y, w, h, visible);
}

void mwf_qz_unregister_control_geometry(uint64_t control_hwnd_id) {
    pthread_mutex_lock(&g_geom_lock);
    for (int i = 0; i < MAX_CTRL_GEOM; i++) {
        if (g_ctrl_geom[i].used && g_ctrl_geom[i].control_id == control_hwnd_id) {
            g_ctrl_geom[i].used = 0;
            break;
        }
    }
    pthread_mutex_unlock(&g_geom_lock);
}

int mwf_qz_gl_find_toplevel(uint64_t control_hwnd_id, uint64_t *out_toplevel_id, int *out_x, int *out_y, int *out_w, int *out_h) {
    int found = 0;
    pthread_mutex_lock(&g_geom_lock);
    for (int i = 0; i < MAX_CTRL_GEOM; i++) {
        if (g_ctrl_geom[i].used && g_ctrl_geom[i].control_id == control_hwnd_id) {
            if (out_toplevel_id) *out_toplevel_id = g_ctrl_geom[i].toplevel_id;
            if (out_x) *out_x = g_ctrl_geom[i].x;
            if (out_y) *out_y = g_ctrl_geom[i].y;
            if (out_w) *out_w = g_ctrl_geom[i].w;
            if (out_h) *out_h = g_ctrl_geom[i].h;
            found = 1;
            break;
        }
    }
    pthread_mutex_unlock(&g_geom_lock);
    return found;
}

int mwf_qz_gl_get_physical_size(uint64_t control_hwnd_id, int *out_w, int *out_h, uint32_t *out_scale_120) {
    /* Prefer exact backing pixel size from the live NSOpenGLView when attached */
    for (int i = 0; i < MAX_GL_SUBVIEWS; i++) {
        MwfQzGLContext *ctx = g_gl_subviews[i];
        if (ctx && ctx->active && ctx->control_id == control_hwnd_id && ctx->gl_view && ctx->gl_view.window) {
            @autoreleasepool {
                NSRect backing = [ctx->gl_view convertRectToBacking:ctx->gl_view.bounds];
                double scale = ctx->gl_view.window.backingScaleFactor;
                if (scale < 1.0) scale = 1.0;
                int pw = (int)llround(backing.size.width);
                int ph = (int)llround(backing.size.height);
                if (pw > 0 && ph > 0) {
                    if (out_w) *out_w = pw;
                    if (out_h) *out_h = ph;
                    if (out_scale_120) *out_scale_120 = (uint32_t)llround(scale * 120.0);
                    return 1;
                }
            }
        }
    }
    uint64_t top_id = 0;
    int lw = 0, lh = 0;
    if (!mwf_qz_gl_find_toplevel(control_hwnd_id, &top_id, NULL, NULL, &lw, &lh)) return 0;
    MwfQzWindow *top = find_window_by_id(top_id);
    uint32_t s120 = (top && !top->destroyed && top->scale_120 >= 60) ? top->scale_120 : 120;
    double scale = s120 / 120.0;
    if (out_w) *out_w = (int)llround(lw * scale);
    if (out_h) *out_h = (int)llround(lh * scale);
    if (out_scale_120) *out_scale_120 = s120;
    return 1;
}

MwfQzGLContext *mwf_qz_gl_create(uint64_t toplevel_hwnd_id, uint64_t control_hwnd_id, int major, int minor, int core_profile, int share_with_current) {
    if (!g_active) mwf_qz_init();
    /* Apple OpenGL supports up to 4.1 Core Profile and 2.1 Legacy Profile */
    if (core_profile) {
        if (major > 4 || (major == 4 && minor > 1)) return NULL;
    } else {
        if (major > 2 || (major == 2 && minor > 1)) return NULL;
    }

    @autoreleasepool {
        NSOpenGLPixelFormatAttribute profileAttr;
        if (!core_profile) {
            profileAttr = NSOpenGLProfileVersionLegacy;
        } else if (major >= 4) {
            profileAttr = NSOpenGLProfileVersion4_1Core;
        } else {
            profileAttr = NSOpenGLProfileVersion3_2Core;
        }

        NSOpenGLPixelFormatAttribute attrs[] = {
            NSOpenGLPFAOpenGLProfile, profileAttr,
            NSOpenGLPFAColorSize, 24,
            NSOpenGLPFAAlphaSize, 8,
            NSOpenGLPFADepthSize, 24,
            NSOpenGLPFADoubleBuffer,
            NSOpenGLPFAAccelerated,
            0
        };
        NSOpenGLPixelFormat *fmt = [[NSOpenGLPixelFormat alloc] initWithAttributes:attrs];
        if (!fmt) return NULL;

        NSOpenGLContext *shareCtx = share_with_current ? [NSOpenGLContext currentContext] : nil;
        NSOpenGLContext *glCtx = [[NSOpenGLContext alloc] initWithFormat:fmt shareContext:shareCtx];
        if (!glCtx) return NULL;

        MwfQzGLContext *ctx = (MwfQzGLContext *)calloc(1, sizeof(MwfQzGLContext));
        if (!ctx) return NULL;
        ctx->toplevel_id = toplevel_hwnd_id;
        ctx->control_id = control_hwnd_id;
        ctx->gl_ctx = glCtx;
        ctx->active = 1;

        if (control_hwnd_id != 0) {
            int x = 0, y = 0, w = 1, h = 1;
            uint64_t found_top = toplevel_hwnd_id;
            mwf_qz_gl_find_toplevel(control_hwnd_id, &found_top, &x, &y, &w, &h);
            if (w < 1) w = 1;
            if (h < 1) h = 1;

            MwfQzGLView *glView = [[MwfQzGLView alloc] initWithFrame:NSMakeRect(x, y, w, h)];
            [glView setWantsBestResolutionOpenGLSurface:YES];
            ctx->gl_view = glView;

            for (int i = 0; i < MAX_GL_SUBVIEWS; i++) {
                if (!g_gl_subviews[i]) {
                    g_gl_subviews[i] = ctx;
                    break;
                }
            }

            if (found_top != 0) {
                attach_gl_view_if_needed(ctx, found_top, x, y, w, h, 1);
            }
        }

        return ctx;
    }
}

void mwf_qz_gl_destroy(MwfQzGLContext *ctx) {
    if (!ctx) return;
    ctx->active = 0;
    for (int i = 0; i < MAX_GL_SUBVIEWS; i++) {
        if (g_gl_subviews[i] == ctx) g_gl_subviews[i] = NULL;
    }
    @autoreleasepool {
        if ([NSOpenGLContext currentContext] == ctx->gl_ctx) {
            [NSOpenGLContext clearCurrentContext];
        }
        if (ctx->gl_ctx) {
            [ctx->gl_ctx clearDrawable];
            ctx->gl_ctx = nil;
        }
        if (ctx->gl_view) {
            [ctx->gl_view removeFromSuperview];
            ctx->gl_view = nil;
        }
    }
    free(ctx);
}

void mwf_qz_gl_make_current(MwfQzGLContext *ctx) {
    @autoreleasepool {
        if (ctx && ctx->gl_ctx) {
            [ctx->gl_ctx makeCurrentContext];
        } else {
            [NSOpenGLContext clearCurrentContext];
        }
    }
}

int mwf_qz_gl_is_current(MwfQzGLContext *ctx) {
    if (!ctx || !ctx->gl_ctx) return 0;
    return ([NSOpenGLContext currentContext] == ctx->gl_ctx) ? 1 : 0;
}

void mwf_qz_gl_set_vsync(MwfQzGLContext *ctx, int interval) {
    if (!ctx || !ctx->gl_ctx) return;
    ctx->vsync_interval = interval ? 1 : 0;
    GLint v = ctx->vsync_interval;
    [ctx->gl_ctx setValues:&v forParameter:NSOpenGLContextParameterSwapInterval];
}

void mwf_qz_gl_swap_buffers(MwfQzGLContext *ctx) {
    if (!ctx || !ctx->gl_ctx) return;
    @autoreleasepool {
        [ctx->gl_ctx flushBuffer];
    }
}

void *mwf_qz_gl_get_proc_address(const char *name) {
    if (!name) return NULL;
    static void *gl_handle = NULL;
    if (!gl_handle) {
        gl_handle = dlopen("/System/Library/Frameworks/OpenGL.framework/OpenGL", RTLD_LAZY | RTLD_GLOBAL);
    }
    return gl_handle ? dlsym(gl_handle, name) : NULL;
}

void *mwf_qz_gl_save_current(void) {
    @autoreleasepool {
        NSOpenGLContext *cur = [NSOpenGLContext currentContext];
        return cur ? (void *)CFBridgingRetain(cur) : NULL;
    }
}

void mwf_qz_gl_restore_current(void *saved) {
    @autoreleasepool {
        if (saved) {
            NSOpenGLContext *ctx = (NSOpenGLContext *)CFBridgingRelease(saved);
            [ctx makeCurrentContext];
        } else {
            [NSOpenGLContext clearCurrentContext];
        }
    }
}

#pragma clang diagnostic pop
