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
    if (event.hasPreciseScrollingDeltas) {
        dy /= 10.0;
        dx /= 10.0;
    }
    MwfQzEvent ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = MWF_QZ_EVENT_POINTER_AXIS;
    ev.hwnd_id = qzWin->hwnd_id;
    ev.x = (int32_t)llround(p.x);
    ev.y = (int32_t)llround(p.y);
    ev.axis_v = (int32_t)llround(dy * 120.0);
    ev.axis_h = (int32_t)llround(-dx * 120.0);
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

- (void)drawRect:(NSRect)dirtyRect {
    (void)dirtyRect;
    if (!qzWin || qzWin->destroyed || !qzWin->pixels) return;
    CGContextRef ctx = [NSGraphicsContext currentContext].CGContext;
    if (!ctx) return;

    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CGDataProviderRef provider = CGDataProviderCreateWithData(
        NULL,
        qzWin->pixels,
        (size_t)qzWin->buf_stride * (size_t)qzWin->buf_h,
        NULL
    );
    CGImageRef img = CGImageCreate(
        (size_t)qzWin->buf_w,
        (size_t)qzWin->buf_h,
        8,
        32,
        (size_t)qzWin->buf_stride,
        cs,
        kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst,
        provider,
        NULL,
        false,
        kCGRenderingIntentDefault
    );
    if (img) {
        NSRect b = self.bounds;
        CGContextSaveGState(ctx);
        /* ContentView is flipped, so invert Y to draw CGImage upright */
        CGContextTranslateCTM(ctx, 0.0, b.size.height);
        CGContextScaleCTM(ctx, 1.0, -1.0);
        CGContextSetInterpolationQuality(ctx, kCGInterpolationNone);
        CGContextDrawImage(ctx, CGRectMake(0, 0, b.size.width, b.size.height), img);
        CGContextRestoreGState(ctx);
        CGImageRelease(img);
    }
    CGDataProviderRelease(provider);
    CGColorSpaceRelease(cs);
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
    return YES;
}

- (BOOL)canBecomeMainWindow {
    return qzWin && !qzWin->is_popup;
}

- (void)windowDidResize:(NSNotification *)notification {
    (void)notification;
    if (!qzWin || qzWin->destroyed) return;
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
    @autoreleasepool {
        NSDate *limit;
        if (timeout_ms <= 0) {
            limit = [NSDate distantPast];
        } else {
            limit = [NSDate dateWithTimeIntervalSinceNow:(double)timeout_ms / 1000.0];
        }

        NSEvent *ev = [NSApp nextEventMatchingMask:NSEventMaskAny
                                         untilDate:limit
                                            inMode:NSDefaultRunLoopMode
                                           dequeue:YES];
        while (ev != nil) {
            if (ev.type != NSEventTypeApplicationDefined) {
                [NSApp sendEvent:ev];
            }
            ev = [NSApp nextEventMatchingMask:NSEventMaskAny
                                    untilDate:[NSDate distantPast]
                                       inMode:NSDefaultRunLoopMode
                                      dequeue:YES];
        }
        [NSApp updateWindows];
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
    win->visible = visible ? 1 : 0;
    @autoreleasepool {
        if (visible) {
            if (win->is_popup && win->parent && win->parent->nswin) {
                [win->parent->nswin addChildWindow:win->nswin ordered:NSWindowAbove];
                [win->nswin orderFrontRegardless];
            } else {
                [win->nswin makeKeyAndOrderFront:nil];
            }
            [win->nswin makeFirstResponder:win->view];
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
    win->width = width;
    win->height = height;
    @autoreleasepool {
        [win->nswin setContentSize:NSMakeSize(width, height)];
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
    ensure_buffer(win);
    if (out_w) *out_w = win->buf_w;
    if (out_h) *out_h = win->buf_h;
    if (out_stride) *out_stride = win->buf_stride;
    return win->pixels;
}

void mwf_qz_window_present(MwfQzWindow *win, int x, int y, int w, int h) {
    if (!win || win->destroyed || !win->view) return;
    (void)x; (void)y; (void)w; (void)h;
    @autoreleasepool {
        [win->view setNeedsDisplay:YES];
        [win->view displayIfNeeded];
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
