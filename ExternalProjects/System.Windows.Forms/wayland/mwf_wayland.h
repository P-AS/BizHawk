#ifndef MWF_WAYLAND_H
#define MWF_WAYLAND_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef enum {
    MWF_WL_EVENT_NONE = 0,
    MWF_WL_EVENT_CONFIGURE = 1,
    MWF_WL_EVENT_CLOSE = 2,
    MWF_WL_EVENT_POINTER_ENTER = 3,
    MWF_WL_EVENT_POINTER_LEAVE = 4,
    MWF_WL_EVENT_POINTER_MOTION = 5,
    MWF_WL_EVENT_POINTER_BUTTON = 6,
    MWF_WL_EVENT_POINTER_AXIS = 7,
    MWF_WL_EVENT_KEY = 8,
    MWF_WL_EVENT_FOCUS_IN = 9,
    MWF_WL_EVENT_FOCUS_OUT = 10,
    MWF_WL_EVENT_POPUP_DONE = 11,
    MWF_WL_EVENT_SCALE = 12,
} MwfWlEventType;

enum {
    MWF_WL_STATE_MAXIMIZED  = 1 << 0,
    MWF_WL_STATE_FULLSCREEN = 1 << 1,
    MWF_WL_STATE_RESIZING   = 1 << 2,
    MWF_WL_STATE_ACTIVATED  = 1 << 3,
};

enum {
    MWF_WL_MOD_SHIFT = 1 << 0,
    MWF_WL_MOD_CTRL  = 1 << 1,
    MWF_WL_MOD_ALT   = 1 << 2,
    MWF_WL_MOD_SUPER = 1 << 3,
    MWF_WL_MOD_CAPS  = 1 << 4,
    MWF_WL_MOD_NUM   = 1 << 5,
};

typedef struct {
    int32_t type;
    int32_t state;       /* pressed / configure states / modifiers */
    uint64_t hwnd_id;
    int32_t x;
    int32_t y;
    uint32_t code;       /* linux button / evdev keycode */
    uint32_t keysym;     /* xkb_keysym_t */
    uint32_t utf32;      /* unicode scalar or 0 */
    uint32_t time_ms;
    int32_t axis_v;      /* wheel delta * 120 */
    int32_t axis_h;
} MwfWlEvent;

typedef struct MwfWlWindow MwfWlWindow;
typedef struct MwfWlEglSubsurface MwfWlEglSubsurface;

/* Lifecycle */
int mwf_wl_init(void);
void mwf_wl_shutdown(void);
int mwf_wl_is_active(void);
void *mwf_wl_get_display(void);
void mwf_wl_wakeup(void);
int mwf_wl_poll_events(int timeout_ms, MwfWlEvent *out_events, int max_events);
void mwf_wl_get_screen_size(int *out_w, int *out_h);

/* Windows */
MwfWlWindow *mwf_wl_window_create(
    uint64_t hwnd_id,
    int width,
    int height,
    int is_popup,
    MwfWlWindow *parent_win,
    int popup_x,
    int popup_y,
    int has_decorations);
void mwf_wl_window_destroy(MwfWlWindow *win);
void mwf_wl_window_set_visible(MwfWlWindow *win, int visible);
void mwf_wl_window_set_title(MwfWlWindow *win, const char *title);
void mwf_wl_window_set_min_max(MwfWlWindow *win, int min_w, int min_h, int max_w, int max_h);
void mwf_wl_window_set_state(MwfWlWindow *win, int state); /* 0=normal, 1=min, 2=max */
void mwf_wl_window_resize(MwfWlWindow *win, int width, int height);
void mwf_wl_window_begin_move(MwfWlWindow *win);
void mwf_wl_window_begin_resize(MwfWlWindow *win, uint32_t edges);
void *mwf_wl_window_get_buffer(MwfWlWindow *win, int *out_w, int *out_h, int *out_stride);
void mwf_wl_window_present(MwfWlWindow *win, int x, int y, int w, int h);
int mwf_wl_window_get_size(MwfWlWindow *win, int *out_w, int *out_h);
uint32_t mwf_wl_window_get_scale_120(MwfWlWindow *win);
void mwf_wl_window_set_parent(MwfWlWindow *win, MwfWlWindow *parent_win);
void mwf_wl_window_set_popup_pos(MwfWlWindow *win, MwfWlWindow *parent_win, int popup_x, int popup_y);

/* Cursors */
void mwf_wl_set_cursor(int shape_id); /* -1 = hidden, 0 = default, 1.. = standard shapes */
void mwf_wl_set_pointer_hidden(int hidden);

/* Clipboard */
void mwf_wl_clipboard_set_text(const char *utf8);
int mwf_wl_clipboard_get_text(char *out_buf, int max_len);

/* EGL Subsurface bridge for BizHawk OpenGLControl */
MwfWlEglSubsurface *mwf_wl_egl_create(
    uint64_t toplevel_hwnd_id,
    uint64_t control_hwnd_id,
    int x,
    int y,
    int width,
    int height);
void *mwf_wl_egl_get_native_window(MwfWlEglSubsurface *sub);
void mwf_wl_egl_update_bounds(uint64_t control_hwnd_id, int x, int y, int width, int height, int visible);
void mwf_wl_egl_destroy(MwfWlEglSubsurface *sub);
int mwf_wl_egl_find_toplevel(uint64_t control_hwnd_id, uint64_t *out_toplevel_id, int *out_x, int *out_y, int *out_w, int *out_h);
int mwf_wl_egl_get_physical_size(uint64_t control_hwnd_id, int *out_w, int *out_h, uint32_t *out_scale_120);
void mwf_wl_register_control_geometry(uint64_t control_hwnd_id, uint64_t toplevel_hwnd_id, int x, int y, int w, int h, int visible);
void mwf_wl_unregister_control_geometry(uint64_t control_hwnd_id);

/* Thread-safe raw input hooks for BizHawk WaylandKeyMouseInput */
void mwf_wl_get_key_bitmap(uint8_t out_keys[32]);
void mwf_wl_consume_relative_mouse(double *out_dx, double *out_dy);

#ifdef __cplusplus
}
#endif

#endif
