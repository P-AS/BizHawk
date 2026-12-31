#ifndef MWF_QUARTZ_H
#define MWF_QUARTZ_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef enum {
    MWF_QZ_EVENT_NONE = 0,
    MWF_QZ_EVENT_CONFIGURE = 1,
    MWF_QZ_EVENT_CLOSE = 2,
    MWF_QZ_EVENT_POINTER_ENTER = 3,
    MWF_QZ_EVENT_POINTER_LEAVE = 4,
    MWF_QZ_EVENT_POINTER_MOTION = 5,
    MWF_QZ_EVENT_POINTER_BUTTON = 6,
    MWF_QZ_EVENT_POINTER_AXIS = 7,
    MWF_QZ_EVENT_KEY = 8,
    MWF_QZ_EVENT_FOCUS_IN = 9,
    MWF_QZ_EVENT_FOCUS_OUT = 10,
    MWF_QZ_EVENT_POPUP_DONE = 11,
    MWF_QZ_EVENT_SCALE = 12,
    MWF_QZ_EVENT_MENU_CLICK = 13,
} MwfQzEventType;

enum {
    MWF_QZ_STATE_MAXIMIZED  = 1 << 0,
    MWF_QZ_STATE_FULLSCREEN = 1 << 1,
    MWF_QZ_STATE_RESIZING   = 1 << 2,
    MWF_QZ_STATE_ACTIVATED  = 1 << 3,
};

enum {
    MWF_QZ_MOD_SHIFT = 1 << 0,
    MWF_QZ_MOD_CTRL  = 1 << 1,
    MWF_QZ_MOD_ALT   = 1 << 2,
    MWF_QZ_MOD_SUPER = 1 << 3,
    MWF_QZ_MOD_CAPS  = 1 << 4,
    MWF_QZ_MOD_NUM   = 1 << 5,
};

typedef struct {
    int32_t type;
    int32_t state;       /* pressed / configure states / modifiers */
    uint64_t hwnd_id;
    int32_t x;
    int32_t y;
    uint32_t code;       /* mouse button (1=left, 2=right, 3=middle, 4=x1, 5=x2) / macOS kVK_* keycode */
    uint32_t keysym;     /* unused on macOS (0) */
    uint32_t utf32;      /* unicode scalar or 0 */
    uint32_t time_ms;
    int32_t axis_v;      /* wheel delta * 120 */
    int32_t axis_h;
} MwfQzEvent;

typedef struct MwfQzWindow MwfQzWindow;

/* Lifecycle */
int mwf_qz_init(void);
void mwf_qz_shutdown(void);
int mwf_qz_is_active(void);
void mwf_qz_wakeup(void);
int mwf_qz_poll_events(int timeout_ms, MwfQzEvent *out_events, int max_events);
void mwf_qz_get_screen_size(int *out_w, int *out_h);

/* Windows */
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
    int can_resize);
void mwf_qz_window_destroy(MwfQzWindow *win);
void mwf_qz_window_set_visible(MwfQzWindow *win, int visible);
void mwf_qz_window_set_title(MwfQzWindow *win, const char *title);
void mwf_qz_window_set_min_max(MwfQzWindow *win, int min_w, int min_h, int max_w, int max_h);
void mwf_qz_window_set_state(MwfQzWindow *win, int state); /* 0=normal, 1=min, 2=max */
void mwf_qz_window_resize(MwfQzWindow *win, int width, int height);
void mwf_qz_window_move(MwfQzWindow *win, int x, int y);
void mwf_qz_window_get_pos(MwfQzWindow *win, int *out_x, int *out_y);
void *mwf_qz_window_get_buffer(MwfQzWindow *win, int *out_w, int *out_h, int *out_stride);
void mwf_qz_window_present(MwfQzWindow *win, int x, int y, int w, int h);
int mwf_qz_window_get_size(MwfQzWindow *win, int *out_w, int *out_h);
uint32_t mwf_qz_window_get_scale_120(MwfQzWindow *win);
void mwf_qz_window_set_parent(MwfQzWindow *win, MwfQzWindow *parent_win);
void mwf_qz_window_set_popup_pos(MwfQzWindow *win, MwfQzWindow *parent_win, int popup_x, int popup_y);
void mwf_qz_window_activate(MwfQzWindow *win);

/* Cursors */
void mwf_qz_set_cursor(int shape_id); /* -1 = hidden, 0 = default, 1.. = standard shapes */
void mwf_qz_set_pointer_hidden(int hidden);

/* Clipboard */
void mwf_qz_clipboard_set_text(const char *utf8);
int mwf_qz_clipboard_get_text(char *out_buf, int max_len);

/* Global macOS menu bar (NSApp.mainMenu) */
typedef void (*MwfQzMenuOpenCallback)(uint32_t item_id);
void mwf_qz_menu_set_open_callback(MwfQzMenuOpenCallback cb);
void mwf_qz_menu_clear(const char *app_name);
void *mwf_qz_menu_add_top(const char *title, uint32_t item_id);
void *mwf_qz_menu_add_item(
    void *parent_menu,
    const char *title,
    const char *key_equiv,
    uint32_t key_mods,
    uint32_t item_id,
    int enabled,
    int checked,
    int is_separator,
    int has_submenu);
void mwf_qz_menu_clear_children(void *submenu);

/* Native macOS NSOpenPanel / NSSavePanel file & folder picker.
 * Returns: 1 = OK (paths written newline-separated into out_paths), 0 = Cancelled, -1 = Error. */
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
    int *out_filter_index);

/* Native macOS OpenGL (NSOpenGLContext + child NSView) bridge for BizHawk OpenGLControl */
typedef struct MwfQzGLContext MwfQzGLContext;
void mwf_qz_register_control_geometry(uint64_t control_hwnd_id, uint64_t toplevel_hwnd_id, int x, int y, int w, int h, int visible);
void mwf_qz_unregister_control_geometry(uint64_t control_hwnd_id);
int mwf_qz_gl_find_toplevel(uint64_t control_hwnd_id, uint64_t *out_toplevel_id, int *out_x, int *out_y, int *out_w, int *out_h);
int mwf_qz_gl_get_physical_size(uint64_t control_hwnd_id, int *out_w, int *out_h, uint32_t *out_scale_120);
MwfQzGLContext *mwf_qz_gl_create(uint64_t toplevel_hwnd_id, uint64_t control_hwnd_id, int major, int minor, int core_profile, int share_with_current);
void mwf_qz_gl_destroy(MwfQzGLContext *ctx);
void mwf_qz_gl_make_current(MwfQzGLContext *ctx);
int mwf_qz_gl_is_current(MwfQzGLContext *ctx);
void mwf_qz_gl_set_vsync(MwfQzGLContext *ctx, int interval);
void mwf_qz_gl_swap_buffers(MwfQzGLContext *ctx);
void *mwf_qz_gl_get_proc_address(const char *name);
void *mwf_qz_gl_save_current(void);
void mwf_qz_gl_restore_current(void *saved);

#ifdef __cplusplus
}
#endif

#endif
