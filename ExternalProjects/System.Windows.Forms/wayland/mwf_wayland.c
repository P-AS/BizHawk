#define _GNU_SOURCE
#include "mwf_wayland.h"

#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/eventfd.h>
#include <sys/mman.h>
#include <unistd.h>

#include <wayland-client.h>
#include <wayland-cursor.h>
#include <wayland-egl.h>
#include <xkbcommon/xkbcommon.h>

#include "xdg-shell-client-protocol.h"
#include "xdg-decoration-unstable-v1-client-protocol.h"
#include "relative-pointer-unstable-v1-client-protocol.h"
#include "cursor-shape-v1-client-protocol.h"
#include "viewporter-client-protocol.h"
#include "fractional-scale-v1-client-protocol.h"

#define EVENT_QUEUE_CAP 4096
#define MAX_WINDOWS 256
#define MAX_SUBSURFACES 64
#define MAX_CTRL_GEOM 2048

struct MwfWlShmBuf {
    struct wl_buffer *buffer;
    void *data;
    size_t size;
    int width;
    int height;
    int stride;
    int busy;
};

struct MwfWlWindow {
    uint64_t hwnd_id;
    struct wl_surface *surface;
    struct wp_viewport *viewport;
    struct wp_fractional_scale_v1 *fractional_scale;
    struct xdg_surface *xdg_surface;
    struct xdg_toplevel *xdg_toplevel;
    struct xdg_popup *xdg_popup;
    struct zxdg_toplevel_decoration_v1 *decoration;

    int is_popup;
    int has_decorations;
    int visible;
    int configured;
    int width;
    int height;
    uint32_t scale_120;
    int pending_width;
    int pending_height;
    int pending_states;
    int min_w, min_h, max_w, max_h;
    int popup_x, popup_y;
    int actual_x, actual_y;
    uint32_t reposition_token;
    MwfWlWindow *parent_win;
    char *title;

    struct MwfWlShmBuf bufs[2];
    int current_buf;
    void *canvas_data;
    int canvas_w;
    int canvas_h;
    int canvas_stride;
};

struct MwfWlEglSubsurface {
    uint64_t toplevel_hwnd_id;
    uint64_t control_hwnd_id;
    MwfWlWindow *parent_win;
    struct wl_surface *surface;
    struct wp_viewport *viewport;
    struct wl_subsurface *subsurface;
    struct wl_egl_window *egl_window;
    int x, y, w, h;
    int phys_w, phys_h;
    uint32_t scale_120;
    int visible;
};

typedef struct {
    uint64_t control_hwnd_id;
    uint64_t toplevel_hwnd_id;
    int x, y, w, h;
    int visible;
    int in_use;
} CtrlGeomEntry;

typedef struct {
    struct wl_display *display;
    struct wl_registry *registry;
    struct wl_compositor *compositor;
    struct wl_subcompositor *subcompositor;
    struct wl_shm *shm;
    struct xdg_wm_base *wm_base;
    uint32_t wm_base_version;
    struct wl_seat *seat;
    struct wl_pointer *pointer;
    struct wl_keyboard *keyboard;
    struct wl_output *output;
    struct wl_data_device_manager *data_device_mgr;
    struct wl_data_device *data_device;
    struct wl_data_source *clipboard_source;
    struct wl_data_offer *clipboard_offer;
    char *clipboard_text;

    struct zxdg_decoration_manager_v1 *decoration_mgr;
    struct zwp_relative_pointer_manager_v1 *rel_pointer_mgr;
    struct zwp_relative_pointer_v1 *rel_pointer;
    struct wp_cursor_shape_manager_v1 *cursor_shape_mgr;
    struct wp_cursor_shape_device_v1 *cursor_shape_dev;
    struct wp_viewporter *viewporter;
    struct wp_fractional_scale_manager_v1 *fractional_scale_mgr;
    uint32_t default_scale_120;

    struct wl_cursor_theme *cursor_theme;
    struct wl_surface *cursor_surface;
    int cursor_shape;
    int pointer_hidden;

    struct xkb_context *xkb_ctx;
    struct xkb_keymap *xkb_keymap;
    struct xkb_state *xkb_state;

    int screen_w;
    int screen_h;

    uint32_t last_serial;
    uint32_t pointer_enter_serial;
    MwfWlWindow *pointer_focus;
    MwfWlWindow *keyboard_focus;
    int32_t pointer_x;
    int32_t pointer_y;
    int32_t modifiers;

    int wakeup_fd;
    int initialized;

    MwfWlWindow *windows[MAX_WINDOWS];
    int window_count;

    MwfWlEglSubsurface *subsurfaces[MAX_SUBSURFACES];
    int subsurface_count;

    CtrlGeomEntry ctrl_geoms[MAX_CTRL_GEOM];
    pthread_mutex_t geom_lock;

    MwfWlEvent queue[EVENT_QUEUE_CAP];
    int q_head;
    int q_tail;
    int q_count;
    pthread_mutex_t queue_lock;

    /* Thread-safe raw input state for BizHawk */
    pthread_mutex_t input_lock;
    uint8_t key_bitmap[32];
    double rel_dx;
    double rel_dy;
} MwfWlState;

static MwfWlState g_wl;

static void push_event(const MwfWlEvent *ev) {
    pthread_mutex_lock(&g_wl.queue_lock);
    if (g_wl.q_count < EVENT_QUEUE_CAP) {
        g_wl.queue[g_wl.q_tail] = *ev;
        g_wl.q_tail = (g_wl.q_tail + 1) % EVENT_QUEUE_CAP;
        g_wl.q_count++;
    }
    pthread_mutex_unlock(&g_wl.queue_lock);
}

static MwfWlWindow *find_window_by_surface(struct wl_surface *surf) {
    if (!surf) return NULL;
    for (int i = 0; i < g_wl.window_count; i++) {
        if (g_wl.windows[i]->surface == surf) return g_wl.windows[i];
    }
    return NULL;
}

static MwfWlWindow *find_window_by_hwnd(uint64_t hwnd_id) {
    for (int i = 0; i < g_wl.window_count; i++) {
        if (g_wl.windows[i]->hwnd_id == hwnd_id) return g_wl.windows[i];
    }
    return NULL;
}

/* ==================== SHM Buffers ==================== */

static void shm_buf_release(void *data, struct wl_buffer *buffer) {
    (void)buffer;
    struct MwfWlShmBuf *b = (struct MwfWlShmBuf *)data;
    b->busy = 0;
}

static const struct wl_buffer_listener shm_buf_listener = {
    .release = shm_buf_release,
};

static void shm_buf_destroy(struct MwfWlShmBuf *b) {
    if (b->buffer) {
        wl_buffer_destroy(b->buffer);
        b->buffer = NULL;
    }
    if (b->data) {
        munmap(b->data, b->size);
        b->data = NULL;
    }
    b->size = 0;
    b->width = 0;
    b->height = 0;
    b->stride = 0;
    b->busy = 0;
}

static int shm_buf_alloc(struct MwfWlShmBuf *b, int w, int h) {
    if (w < 1) w = 1;
    if (h < 1) h = 1;
    int stride = w * 4;
    size_t size = (size_t)stride * (size_t)h;

    if (b->data && b->width == w && b->height == h) {
        return 1;
    }
    shm_buf_destroy(b);

    int fd = memfd_create("mwf-wl-shm", MFD_CLOEXEC);
    if (fd < 0) return 0;
    if (ftruncate(fd, (off_t)size) < 0) {
        close(fd);
        return 0;
    }
    void *data = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (data == MAP_FAILED) {
        close(fd);
        return 0;
    }
    /* Initialize opaque light gray/white so uninitialized alpha never shows black */
    memset(data, 0xFF, size);

    struct wl_shm_pool *pool = wl_shm_create_pool(g_wl.shm, fd, (int32_t)size);
    close(fd);
    if (!pool) {
        munmap(data, size);
        return 0;
    }
    struct wl_buffer *buf = wl_shm_pool_create_buffer(pool, 0, w, h, stride, WL_SHM_FORMAT_ARGB8888);
    wl_shm_pool_destroy(pool);
    if (!buf) {
        munmap(data, size);
        return 0;
    }
    wl_buffer_add_listener(buf, &shm_buf_listener, b);

    b->buffer = buf;
    b->data = data;
    b->size = size;
    b->width = w;
    b->height = h;
    b->stride = stride;
    b->busy = 0;
    return 1;
}

/* ==================== Cursors ==================== */

static uint32_t shape_id_to_wp(int shape_id) {
    switch (shape_id) {
        case 1: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_CROSSHAIR;
        case 2: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_TEXT;
        case 3: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_WAIT;
        case 4: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_POINTER;
        case 5: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_NS_RESIZE;
        case 6: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_EW_RESIZE;
        case 7: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_NESW_RESIZE;
        case 8: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_NWSE_RESIZE;
        case 9: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_MOVE;
        case 10: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_NOT_ALLOWED;
        case 11: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_PROGRESS;
        case 12: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_HELP;
        default: return WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_DEFAULT;
    }
}

static const char *shape_id_to_name(int shape_id) {
    switch (shape_id) {
        case 1: return "crosshair";
        case 2: return "xterm";
        case 3: return "watch";
        case 4: return "hand2";
        case 5: return "sb_v_double_arrow";
        case 6: return "sb_h_double_arrow";
        case 7: return "bd_double_arrow";
        case 8: return "fd_double_arrow";
        case 9: return "fleur";
        case 10: return "not-allowed";
        case 11: return "left_ptr_watch";
        case 12: return "question_arrow";
        default: return "left_ptr";
    }
}

static void apply_cursor(void) {
    if (!g_wl.pointer || !g_wl.pointer_focus) return;
    if (g_wl.pointer_hidden || g_wl.cursor_shape < 0) {
        wl_pointer_set_cursor(g_wl.pointer, g_wl.pointer_enter_serial, NULL, 0, 0);
        return;
    }
    if (g_wl.cursor_shape_dev) {
        wp_cursor_shape_device_v1_set_shape(
            g_wl.cursor_shape_dev,
            g_wl.pointer_enter_serial,
            shape_id_to_wp(g_wl.cursor_shape));
        return;
    }
    if (g_wl.cursor_theme && g_wl.cursor_surface) {
        struct wl_cursor *cur = wl_cursor_theme_get_cursor(g_wl.cursor_theme, shape_id_to_name(g_wl.cursor_shape));
        if (!cur) cur = wl_cursor_theme_get_cursor(g_wl.cursor_theme, "left_ptr");
        if (cur && cur->image_count > 0) {
            struct wl_cursor_image *img = cur->images[0];
            struct wl_buffer *buf = wl_cursor_image_get_buffer(img);
            wl_pointer_set_cursor(g_wl.pointer, g_wl.pointer_enter_serial, g_wl.cursor_surface,
                                  (int32_t)img->hotspot_x, (int32_t)img->hotspot_y);
            wl_surface_attach(g_wl.cursor_surface, buf, 0, 0);
            wl_surface_damage_buffer(g_wl.cursor_surface, 0, 0, (int32_t)img->width, (int32_t)img->height);
            wl_surface_commit(g_wl.cursor_surface);
        }
    }
}

/* ==================== Pointer & Relative Pointer ==================== */

static void pointer_enter(void *data, struct wl_pointer *pointer, uint32_t serial,
                          struct wl_surface *surface, wl_fixed_t sx, wl_fixed_t sy) {
    (void)data; (void)pointer;
    g_wl.last_serial = serial;
    g_wl.pointer_enter_serial = serial;
    MwfWlWindow *win = find_window_by_surface(surface);
    g_wl.pointer_focus = win;
    g_wl.pointer_x = wl_fixed_to_int(sx);
    g_wl.pointer_y = wl_fixed_to_int(sy);
    apply_cursor();
    if (win) {
        MwfWlEvent ev = {0};
        ev.type = MWF_WL_EVENT_POINTER_ENTER;
        ev.hwnd_id = win->hwnd_id;
        ev.x = g_wl.pointer_x;
        ev.y = g_wl.pointer_y;
        push_event(&ev);
    }
}

static void pointer_leave(void *data, struct wl_pointer *pointer, uint32_t serial,
                          struct wl_surface *surface) {
    (void)data; (void)pointer; (void)serial;
    MwfWlWindow *win = find_window_by_surface(surface);
    if (g_wl.pointer_focus == win) {
        g_wl.pointer_focus = NULL;
    }
    if (win) {
        MwfWlEvent ev = {0};
        ev.type = MWF_WL_EVENT_POINTER_LEAVE;
        ev.hwnd_id = win->hwnd_id;
        ev.x = g_wl.pointer_x;
        ev.y = g_wl.pointer_y;
        push_event(&ev);
    }
}

static void pointer_motion(void *data, struct wl_pointer *pointer, uint32_t time,
                           wl_fixed_t sx, wl_fixed_t sy) {
    (void)data; (void)pointer;
    g_wl.pointer_x = wl_fixed_to_int(sx);
    g_wl.pointer_y = wl_fixed_to_int(sy);
    if (g_wl.pointer_focus) {
        MwfWlEvent ev = {0};
        ev.type = MWF_WL_EVENT_POINTER_MOTION;
        ev.hwnd_id = g_wl.pointer_focus->hwnd_id;
        ev.x = g_wl.pointer_x;
        ev.y = g_wl.pointer_y;
        ev.time_ms = time;
        push_event(&ev);
    }
}

static void pointer_button(void *data, struct wl_pointer *pointer, uint32_t serial,
                           uint32_t time, uint32_t button, uint32_t state) {
    (void)data; (void)pointer;
    g_wl.last_serial = serial;
    if (g_wl.pointer_focus) {
        MwfWlEvent ev = {0};
        ev.type = MWF_WL_EVENT_POINTER_BUTTON;
        ev.hwnd_id = g_wl.pointer_focus->hwnd_id;
        ev.code = button;
        ev.state = (state == WL_POINTER_BUTTON_STATE_PRESSED) ? 1 : 0;
        ev.x = g_wl.pointer_x;
        ev.y = g_wl.pointer_y;
        ev.time_ms = time;
        push_event(&ev);
    }
}

static void pointer_axis(void *data, struct wl_pointer *pointer, uint32_t time,
                         uint32_t axis, wl_fixed_t value) {
    (void)data; (void)pointer;
    if (!g_wl.pointer_focus) return;
    double v = wl_fixed_to_double(value);
    /* Wayland +Y is scroll down; Win32 WM_MOUSEWHEEL +120 is scroll up */
    int32_t delta = (int32_t)(-v * 12.0);
    if (delta == 0 && v != 0.0) delta = (v > 0.0) ? -120 : 120;
    MwfWlEvent ev = {0};
    ev.type = MWF_WL_EVENT_POINTER_AXIS;
    ev.hwnd_id = g_wl.pointer_focus->hwnd_id;
    ev.x = g_wl.pointer_x;
    ev.y = g_wl.pointer_y;
    ev.time_ms = time;
    if (axis == WL_POINTER_AXIS_VERTICAL_SCROLL) ev.axis_v = delta;
    else ev.axis_h = -delta;
    push_event(&ev);
}

static void pointer_frame(void *d, struct wl_pointer *p) { (void)d; (void)p; }
static void pointer_axis_source(void *d, struct wl_pointer *p, uint32_t s) { (void)d; (void)p; (void)s; }
static void pointer_axis_stop(void *d, struct wl_pointer *p, uint32_t t, uint32_t a) { (void)d; (void)p; (void)t; (void)a; }
static void pointer_axis_discrete(void *d, struct wl_pointer *p, uint32_t a, int32_t dis) { (void)d; (void)p; (void)a; (void)dis; }
static void pointer_axis_value120(void *d, struct wl_pointer *p, uint32_t a, int32_t v120) { (void)d; (void)p; (void)a; (void)v120; }
static void pointer_axis_rel_dir(void *d, struct wl_pointer *p, uint32_t a, uint32_t dir) { (void)d; (void)p; (void)a; (void)dir; }

static const struct wl_pointer_listener pointer_listener = {
    .enter = pointer_enter,
    .leave = pointer_leave,
    .motion = pointer_motion,
    .button = pointer_button,
    .axis = pointer_axis,
    .frame = pointer_frame,
    .axis_source = pointer_axis_source,
    .axis_stop = pointer_axis_stop,
    .axis_discrete = pointer_axis_discrete,
    .axis_value120 = pointer_axis_value120,
    .axis_relative_direction = pointer_axis_rel_dir,
};

static void rel_pointer_motion(void *data, struct zwp_relative_pointer_v1 *rp,
                               uint32_t utime_hi, uint32_t utime_lo,
                               wl_fixed_t dx, wl_fixed_t dy,
                               wl_fixed_t dx_unaccel, wl_fixed_t dy_unaccel) {
    (void)data; (void)rp; (void)utime_hi; (void)utime_lo; (void)dx; (void)dy;
    pthread_mutex_lock(&g_wl.input_lock);
    g_wl.rel_dx += wl_fixed_to_double(dx_unaccel);
    g_wl.rel_dy += wl_fixed_to_double(dy_unaccel);
    pthread_mutex_unlock(&g_wl.input_lock);
}

static const struct zwp_relative_pointer_v1_listener rel_pointer_listener = {
    .relative_motion = rel_pointer_motion,
};

/* ==================== Keyboard (xkbcommon) ==================== */

static void keyboard_keymap(void *data, struct wl_keyboard *kb, uint32_t format, int32_t fd, uint32_t size) {
    (void)data; (void)kb;
    if (format != WL_KEYBOARD_KEYMAP_FORMAT_XKB_V1) {
        close(fd);
        return;
    }
    char *map_str = mmap(NULL, size, PROT_READ, MAP_PRIVATE, fd, 0);
    close(fd);
    if (map_str == MAP_FAILED) return;

    struct xkb_keymap *km = xkb_keymap_new_from_string(
        g_wl.xkb_ctx, map_str, XKB_KEYMAP_FORMAT_TEXT_V1, XKB_KEYMAP_COMPILE_NO_FLAGS);
    munmap(map_str, size);
    if (!km) return;

    struct xkb_state *st = xkb_state_new(km);
    if (!st) {
        xkb_keymap_unref(km);
        return;
    }
    if (g_wl.xkb_state) xkb_state_unref(g_wl.xkb_state);
    if (g_wl.xkb_keymap) xkb_keymap_unref(g_wl.xkb_keymap);
    g_wl.xkb_keymap = km;
    g_wl.xkb_state = st;
}

static void keyboard_enter(void *data, struct wl_keyboard *kb, uint32_t serial,
                           struct wl_surface *surface, struct wl_array *keys) {
    (void)data; (void)kb;
    g_wl.last_serial = serial;
    MwfWlWindow *win = find_window_by_surface(surface);
    g_wl.keyboard_focus = win;

    pthread_mutex_lock(&g_wl.input_lock);
    memset(g_wl.key_bitmap, 0, sizeof(g_wl.key_bitmap));
    uint32_t *k;
    wl_array_for_each(k, keys) {
        if (*k < 256) g_wl.key_bitmap[*k >> 3] |= (uint8_t)(1u << (*k & 7));
    }
    pthread_mutex_unlock(&g_wl.input_lock);

    if (win) {
        MwfWlEvent ev = {0};
        ev.type = MWF_WL_EVENT_FOCUS_IN;
        ev.hwnd_id = win->hwnd_id;
        push_event(&ev);
    }
}

static void keyboard_leave(void *data, struct wl_keyboard *kb, uint32_t serial,
                           struct wl_surface *surface) {
    (void)data; (void)kb; (void)serial;
    MwfWlWindow *win = find_window_by_surface(surface);
    if (g_wl.keyboard_focus == win) {
        g_wl.keyboard_focus = NULL;
    }
    pthread_mutex_lock(&g_wl.input_lock);
    memset(g_wl.key_bitmap, 0, sizeof(g_wl.key_bitmap));
    pthread_mutex_unlock(&g_wl.input_lock);

    if (win) {
        MwfWlEvent ev = {0};
        ev.type = MWF_WL_EVENT_FOCUS_OUT;
        ev.hwnd_id = win->hwnd_id;
        push_event(&ev);
    }
}

static void keyboard_key(void *data, struct wl_keyboard *kb, uint32_t serial,
                         uint32_t time, uint32_t key, uint32_t state) {
    (void)data; (void)kb;
    g_wl.last_serial = serial;
    int pressed = (state == WL_KEYBOARD_KEY_STATE_PRESSED) ? 1 : 0;

    pthread_mutex_lock(&g_wl.input_lock);
    if (key < 256) {
        if (pressed) g_wl.key_bitmap[key >> 3] |= (uint8_t)(1u << (key & 7));
        else g_wl.key_bitmap[key >> 3] &= (uint8_t)~(1u << (key & 7));
    }
    pthread_mutex_unlock(&g_wl.input_lock);

    if (!g_wl.keyboard_focus) return;

    uint32_t keysym = 0;
    uint32_t utf32 = 0;
    if (g_wl.xkb_state) {
        xkb_keycode_t xkb_code = key + 8;
        keysym = xkb_state_key_get_one_sym(g_wl.xkb_state, xkb_code);
        if (pressed) {
            utf32 = xkb_state_key_get_utf32(g_wl.xkb_state, xkb_code);
        }
    }

    MwfWlEvent ev = {0};
    ev.type = MWF_WL_EVENT_KEY;
    ev.hwnd_id = g_wl.keyboard_focus->hwnd_id;
    ev.code = key;
    ev.keysym = keysym;
    ev.utf32 = utf32;
    ev.state = (pressed ? 1 : 0) | (g_wl.modifiers << 8);
    ev.time_ms = time;
    push_event(&ev);
}

static void keyboard_modifiers(void *data, struct wl_keyboard *kb, uint32_t serial,
                               uint32_t depressed, uint32_t latched, uint32_t locked, uint32_t group) {
    (void)data; (void)kb; (void)serial;
    if (!g_wl.xkb_state) return;
    xkb_state_update_mask(g_wl.xkb_state, depressed, latched, locked, 0, 0, group);
    int32_t mods = 0;
    if (xkb_state_mod_name_is_active(g_wl.xkb_state, XKB_MOD_NAME_SHIFT, XKB_STATE_MODS_EFFECTIVE) > 0) mods |= MWF_WL_MOD_SHIFT;
    if (xkb_state_mod_name_is_active(g_wl.xkb_state, XKB_MOD_NAME_CTRL, XKB_STATE_MODS_EFFECTIVE) > 0)  mods |= MWF_WL_MOD_CTRL;
    if (xkb_state_mod_name_is_active(g_wl.xkb_state, XKB_MOD_NAME_ALT, XKB_STATE_MODS_EFFECTIVE) > 0)   mods |= MWF_WL_MOD_ALT;
    if (xkb_state_mod_name_is_active(g_wl.xkb_state, XKB_MOD_NAME_LOGO, XKB_STATE_MODS_EFFECTIVE) > 0)  mods |= MWF_WL_MOD_SUPER;
    if (xkb_state_mod_name_is_active(g_wl.xkb_state, XKB_MOD_NAME_CAPS, XKB_STATE_MODS_EFFECTIVE) > 0)  mods |= MWF_WL_MOD_CAPS;
    if (xkb_state_mod_name_is_active(g_wl.xkb_state, XKB_MOD_NAME_NUM, XKB_STATE_MODS_EFFECTIVE) > 0)   mods |= MWF_WL_MOD_NUM;
    g_wl.modifiers = mods;
}

static void keyboard_repeat_info(void *d, struct wl_keyboard *k, int32_t r, int32_t del) {
    (void)d; (void)k; (void)r; (void)del;
}

static const struct wl_keyboard_listener keyboard_listener = {
    .keymap = keyboard_keymap,
    .enter = keyboard_enter,
    .leave = keyboard_leave,
    .key = keyboard_key,
    .modifiers = keyboard_modifiers,
    .repeat_info = keyboard_repeat_info,
};

/* ==================== Seat ==================== */

static void seat_capabilities(void *data, struct wl_seat *seat, uint32_t caps) {
    (void)data;
    if ((caps & WL_SEAT_CAPABILITY_POINTER) && !g_wl.pointer) {
        g_wl.pointer = wl_seat_get_pointer(seat);
        wl_pointer_add_listener(g_wl.pointer, &pointer_listener, NULL);
        if (g_wl.rel_pointer_mgr && !g_wl.rel_pointer) {
            g_wl.rel_pointer = zwp_relative_pointer_manager_v1_get_relative_pointer(g_wl.rel_pointer_mgr, g_wl.pointer);
            zwp_relative_pointer_v1_add_listener(g_wl.rel_pointer, &rel_pointer_listener, NULL);
        }
        if (g_wl.cursor_shape_mgr && !g_wl.cursor_shape_dev) {
            g_wl.cursor_shape_dev = wp_cursor_shape_manager_v1_get_pointer(g_wl.cursor_shape_mgr, g_wl.pointer);
        }
    } else if (!(caps & WL_SEAT_CAPABILITY_POINTER) && g_wl.pointer) {
        if (g_wl.cursor_shape_dev) { wp_cursor_shape_device_v1_destroy(g_wl.cursor_shape_dev); g_wl.cursor_shape_dev = NULL; }
        if (g_wl.rel_pointer) { zwp_relative_pointer_v1_destroy(g_wl.rel_pointer); g_wl.rel_pointer = NULL; }
        wl_pointer_destroy(g_wl.pointer);
        g_wl.pointer = NULL;
    }

    if ((caps & WL_SEAT_CAPABILITY_KEYBOARD) && !g_wl.keyboard) {
        g_wl.keyboard = wl_seat_get_keyboard(seat);
        wl_keyboard_add_listener(g_wl.keyboard, &keyboard_listener, NULL);
    } else if (!(caps & WL_SEAT_CAPABILITY_KEYBOARD) && g_wl.keyboard) {
        wl_keyboard_destroy(g_wl.keyboard);
        g_wl.keyboard = NULL;
    }
}

static void seat_name(void *d, struct wl_seat *s, const char *n) { (void)d; (void)s; (void)n; }

static const struct wl_seat_listener seat_listener = {
    .capabilities = seat_capabilities,
    .name = seat_name,
};

/* ==================== Output ==================== */

static void output_geometry(void *d, struct wl_output *o, int32_t x, int32_t y, int32_t pw, int32_t ph,
                            int32_t sub, const char *mk, const char *md, int32_t tr) {
    (void)d; (void)o; (void)x; (void)y; (void)pw; (void)ph; (void)sub; (void)mk; (void)md; (void)tr;
}
static void output_mode(void *d, struct wl_output *o, uint32_t flags, int32_t w, int32_t h, int32_t r) {
    (void)d; (void)o; (void)r;
    if (flags & WL_OUTPUT_MODE_CURRENT) {
        if (w > 0 && h > 0) {
            g_wl.screen_w = w;
            g_wl.screen_h = h;
        }
    }
}
static void output_done(void *d, struct wl_output *o) { (void)d; (void)o; }
static void output_scale(void *d, struct wl_output *o, int32_t f) {
    (void)d; (void)o;
    if (f > 1 && g_wl.default_scale_120 <= 120) {
        g_wl.default_scale_120 = (uint32_t)f * 120u;
    }
}
static void output_name(void *d, struct wl_output *o, const char *n) { (void)d; (void)o; (void)n; }
static void output_desc(void *d, struct wl_output *o, const char *desc) { (void)d; (void)o; (void)desc; }

static const struct wl_output_listener output_listener = {
    .geometry = output_geometry,
    .mode = output_mode,
    .done = output_done,
    .scale = output_scale,
    .name = output_name,
    .description = output_desc,
};

/* ==================== Clipboard (wl_data_device) ==================== */

static void data_source_target(void *d, struct wl_data_source *s, const char *m) { (void)d; (void)s; (void)m; }
static void data_source_send(void *d, struct wl_data_source *s, const char *mime, int32_t fd) {
    (void)d; (void)s; (void)mime;
    if (g_wl.clipboard_text) {
        size_t len = strlen(g_wl.clipboard_text);
        size_t off = 0;
        while (off < len) {
            ssize_t n = write(fd, g_wl.clipboard_text + off, len - off);
            if (n <= 0) break;
            off += (size_t)n;
        }
    }
    close(fd);
}
static void data_source_cancelled(void *d, struct wl_data_source *s) {
    (void)d;
    if (g_wl.clipboard_source == s) g_wl.clipboard_source = NULL;
    wl_data_source_destroy(s);
}
static void data_source_dnd_drop(void *d, struct wl_data_source *s) { (void)d; (void)s; }
static void data_source_dnd_fin(void *d, struct wl_data_source *s) { (void)d; (void)s; }
static void data_source_action(void *d, struct wl_data_source *s, uint32_t a) { (void)d; (void)s; (void)a; }

static const struct wl_data_source_listener data_source_listener = {
    .target = data_source_target,
    .send = data_source_send,
    .cancelled = data_source_cancelled,
    .dnd_drop_performed = data_source_dnd_drop,
    .dnd_finished = data_source_dnd_fin,
    .action = data_source_action,
};

static void data_offer_offer(void *d, struct wl_data_offer *o, const char *m) { (void)d; (void)o; (void)m; }
static void data_offer_src_act(void *d, struct wl_data_offer *o, uint32_t a) { (void)d; (void)o; (void)a; }
static void data_offer_act(void *d, struct wl_data_offer *o, uint32_t a) { (void)d; (void)o; (void)a; }

static const struct wl_data_offer_listener data_offer_listener = {
    .offer = data_offer_offer,
    .source_actions = data_offer_src_act,
    .action = data_offer_act,
};

static void data_device_offer(void *d, struct wl_data_device *dev, struct wl_data_offer *id) {
    (void)d; (void)dev;
    if (id) wl_data_offer_add_listener(id, &data_offer_listener, NULL);
}
static void data_device_enter(void *d, struct wl_data_device *dev, uint32_t s, struct wl_surface *sf,
                              wl_fixed_t x, wl_fixed_t y, struct wl_data_offer *id) {
    (void)d; (void)dev; (void)s; (void)sf; (void)x; (void)y; (void)id;
}
static void data_device_leave(void *d, struct wl_data_device *dev) { (void)d; (void)dev; }
static void data_device_motion(void *d, struct wl_data_device *dev, uint32_t t, wl_fixed_t x, wl_fixed_t y) {
    (void)d; (void)dev; (void)t; (void)x; (void)y;
}
static void data_device_drop(void *d, struct wl_data_device *dev) { (void)d; (void)dev; }
static void data_device_selection(void *d, struct wl_data_device *dev, struct wl_data_offer *id) {
    (void)d; (void)dev;
    if (g_wl.clipboard_offer && g_wl.clipboard_offer != id) {
        wl_data_offer_destroy(g_wl.clipboard_offer);
    }
    g_wl.clipboard_offer = id;
}

static const struct wl_data_device_listener data_device_listener = {
    .data_offer = data_device_offer,
    .enter = data_device_enter,
    .leave = data_device_leave,
    .motion = data_device_motion,
    .drop = data_device_drop,
    .selection = data_device_selection,
};

/* ==================== XDG WM Base & Registry ==================== */

static void wm_base_ping(void *data, struct xdg_wm_base *wm_base, uint32_t serial) {
    (void)data;
    xdg_wm_base_pong(wm_base, serial);
}

static const struct xdg_wm_base_listener wm_base_listener = {
    .ping = wm_base_ping,
};

static void registry_global(void *data, struct wl_registry *reg, uint32_t name,
                            const char *iface, uint32_t version) {
    (void)data;
    if (strcmp(iface, wl_compositor_interface.name) == 0) {
        g_wl.compositor = wl_registry_bind(reg, name, &wl_compositor_interface, version < 4 ? version : 4);
    } else if (strcmp(iface, wl_subcompositor_interface.name) == 0) {
        g_wl.subcompositor = wl_registry_bind(reg, name, &wl_subcompositor_interface, 1);
    } else if (strcmp(iface, wl_shm_interface.name) == 0) {
        g_wl.shm = wl_registry_bind(reg, name, &wl_shm_interface, 1);
    } else if (strcmp(iface, xdg_wm_base_interface.name) == 0) {
        uint32_t bind_ver = version < 6 ? version : 6;
        g_wl.wm_base_version = bind_ver;
        g_wl.wm_base = wl_registry_bind(reg, name, &xdg_wm_base_interface, bind_ver);
        xdg_wm_base_add_listener(g_wl.wm_base, &wm_base_listener, NULL);
    } else if (strcmp(iface, wl_seat_interface.name) == 0 && !g_wl.seat) {
        g_wl.seat = wl_registry_bind(reg, name, &wl_seat_interface, version < 7 ? version : 7);
        wl_seat_add_listener(g_wl.seat, &seat_listener, NULL);
    } else if (strcmp(iface, wl_output_interface.name) == 0 && !g_wl.output) {
        g_wl.output = wl_registry_bind(reg, name, &wl_output_interface, version < 4 ? version : 4);
        wl_output_add_listener(g_wl.output, &output_listener, NULL);
    } else if (strcmp(iface, wl_data_device_manager_interface.name) == 0) {
        g_wl.data_device_mgr = wl_registry_bind(reg, name, &wl_data_device_manager_interface, version < 3 ? version : 3);
    } else if (strcmp(iface, zxdg_decoration_manager_v1_interface.name) == 0) {
        g_wl.decoration_mgr = wl_registry_bind(reg, name, &zxdg_decoration_manager_v1_interface, 1);
    } else if (strcmp(iface, zwp_relative_pointer_manager_v1_interface.name) == 0) {
        g_wl.rel_pointer_mgr = wl_registry_bind(reg, name, &zwp_relative_pointer_manager_v1_interface, 1);
    } else if (strcmp(iface, wp_cursor_shape_manager_v1_interface.name) == 0) {
        g_wl.cursor_shape_mgr = wl_registry_bind(reg, name, &wp_cursor_shape_manager_v1_interface, 1);
    } else if (strcmp(iface, wp_viewporter_interface.name) == 0) {
        g_wl.viewporter = wl_registry_bind(reg, name, &wp_viewporter_interface, 1);
    } else if (strcmp(iface, wp_fractional_scale_manager_v1_interface.name) == 0) {
        g_wl.fractional_scale_mgr = wl_registry_bind(reg, name, &wp_fractional_scale_manager_v1_interface, 1);
    }
}

static void registry_global_remove(void *d, struct wl_registry *r, uint32_t n) { (void)d; (void)r; (void)n; }

static const struct wl_registry_listener registry_listener = {
    .global = registry_global,
    .global_remove = registry_global_remove,
};

/* ==================== Public Lifecycle API ==================== */

int mwf_wl_init(void) {
    if (g_wl.initialized) return 1;
    memset(&g_wl, 0, sizeof(g_wl));
    g_wl.screen_w = 1920;
    g_wl.screen_h = 1080;
    g_wl.default_scale_120 = 120;
    g_wl.wakeup_fd = -1;

    pthread_mutex_init(&g_wl.queue_lock, NULL);
    pthread_mutex_init(&g_wl.input_lock, NULL);
    pthread_mutex_init(&g_wl.geom_lock, NULL);

    g_wl.display = wl_display_connect(NULL);
    if (!g_wl.display) return 0;

    g_wl.xkb_ctx = xkb_context_new(XKB_CONTEXT_NO_FLAGS);
    g_wl.wakeup_fd = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);

    g_wl.registry = wl_display_get_registry(g_wl.display);
    wl_registry_add_listener(g_wl.registry, &registry_listener, NULL);
    wl_display_roundtrip(g_wl.display);

    if (!g_wl.compositor || !g_wl.shm || !g_wl.wm_base) {
        mwf_wl_shutdown();
        return 0;
    }

    if (g_wl.data_device_mgr && g_wl.seat) {
        g_wl.data_device = wl_data_device_manager_get_data_device(g_wl.data_device_mgr, g_wl.seat);
        wl_data_device_add_listener(g_wl.data_device, &data_device_listener, NULL);
    }

    g_wl.cursor_theme = wl_cursor_theme_load(NULL, 24, g_wl.shm);
    g_wl.cursor_surface = wl_compositor_create_surface(g_wl.compositor);

    /* Second roundtrip to receive seat capabilities, output mode, keymap */
    wl_display_roundtrip(g_wl.display);

    if (g_wl.pointer && g_wl.rel_pointer_mgr && !g_wl.rel_pointer) {
        g_wl.rel_pointer = zwp_relative_pointer_manager_v1_get_relative_pointer(g_wl.rel_pointer_mgr, g_wl.pointer);
        zwp_relative_pointer_v1_add_listener(g_wl.rel_pointer, &rel_pointer_listener, NULL);
    }
    if (g_wl.pointer && g_wl.cursor_shape_mgr && !g_wl.cursor_shape_dev) {
        g_wl.cursor_shape_dev = wp_cursor_shape_manager_v1_get_pointer(g_wl.cursor_shape_mgr, g_wl.pointer);
    }
    wl_display_flush(g_wl.display);

    g_wl.initialized = 1;
    return 1;
}

void mwf_wl_shutdown(void) {
    g_wl.initialized = 0;
    if (g_wl.clipboard_source) { wl_data_source_destroy(g_wl.clipboard_source); g_wl.clipboard_source = NULL; }
    if (g_wl.clipboard_offer) { wl_data_offer_destroy(g_wl.clipboard_offer); g_wl.clipboard_offer = NULL; }
    free(g_wl.clipboard_text);
    g_wl.clipboard_text = NULL;
    if (g_wl.cursor_surface) { wl_surface_destroy(g_wl.cursor_surface); g_wl.cursor_surface = NULL; }
    if (g_wl.cursor_theme) { wl_cursor_theme_destroy(g_wl.cursor_theme); g_wl.cursor_theme = NULL; }
    if (g_wl.cursor_shape_dev) { wp_cursor_shape_device_v1_destroy(g_wl.cursor_shape_dev); g_wl.cursor_shape_dev = NULL; }
    if (g_wl.rel_pointer) { zwp_relative_pointer_v1_destroy(g_wl.rel_pointer); g_wl.rel_pointer = NULL; }
    if (g_wl.xkb_state) { xkb_state_unref(g_wl.xkb_state); g_wl.xkb_state = NULL; }
    if (g_wl.xkb_keymap) { xkb_keymap_unref(g_wl.xkb_keymap); g_wl.xkb_keymap = NULL; }
    if (g_wl.xkb_ctx) { xkb_context_unref(g_wl.xkb_ctx); g_wl.xkb_ctx = NULL; }
    if (g_wl.wakeup_fd >= 0) { close(g_wl.wakeup_fd); g_wl.wakeup_fd = -1; }
    if (g_wl.display) { wl_display_disconnect(g_wl.display); g_wl.display = NULL; }
}

int mwf_wl_is_active(void) {
    return g_wl.initialized ? 1 : 0;
}

void *mwf_wl_get_display(void) {
    return g_wl.display;
}

void mwf_wl_wakeup(void) {
    if (g_wl.wakeup_fd >= 0) {
        uint64_t one = 1;
        ssize_t r = write(g_wl.wakeup_fd, &one, sizeof(one));
        (void)r;
    }
}

void mwf_wl_get_screen_size(int *out_w, int *out_h) {
    int w = g_wl.screen_w > 0 ? g_wl.screen_w : 1920;
    int h = g_wl.screen_h > 0 ? g_wl.screen_h : 1080;
    uint32_t s = g_wl.default_scale_120 >= 60 ? g_wl.default_scale_120 : 120;
    if (s > 120) {
        w = (int)(((int64_t)w * 120 + (int64_t)(s / 2)) / (int64_t)s);
        h = (int)(((int64_t)h * 120 + (int64_t)(s / 2)) / (int64_t)s);
    }
    if (out_w) *out_w = w > 0 ? w : 1920;
    if (out_h) *out_h = h > 0 ? h : 1080;
}

int mwf_wl_poll_events(int timeout_ms, MwfWlEvent *out_events, int max_events) {
    if (!g_wl.initialized || !g_wl.display) return 0;

    wl_display_dispatch_pending(g_wl.display);
    wl_display_flush(g_wl.display);

    /* If events are already queued, don't block */
    pthread_mutex_lock(&g_wl.queue_lock);
    int have_queued = g_wl.q_count > 0;
    pthread_mutex_unlock(&g_wl.queue_lock);

    int eff_timeout = have_queued ? 0 : timeout_ms;

    if (wl_display_prepare_read(g_wl.display) == 0) {
        wl_display_flush(g_wl.display);
        struct pollfd fds[2];
        fds[0].fd = wl_display_get_fd(g_wl.display);
        fds[0].events = POLLIN;
        fds[0].revents = 0;
        fds[1].fd = g_wl.wakeup_fd;
        fds[1].events = POLLIN;
        fds[1].revents = 0;

        int ret = poll(fds, g_wl.wakeup_fd >= 0 ? 2 : 1, eff_timeout);
        if (ret > 0 && (fds[0].revents & POLLIN)) {
            wl_display_read_events(g_wl.display);
        } else {
            wl_display_cancel_read(g_wl.display);
        }
        if (ret > 0 && (fds[1].revents & POLLIN)) {
            uint64_t v;
            while (read(g_wl.wakeup_fd, &v, sizeof(v)) > 0) {}
        }
        wl_display_dispatch_pending(g_wl.display);
    } else {
        wl_display_dispatch_pending(g_wl.display);
    }

    int count = 0;
    pthread_mutex_lock(&g_wl.queue_lock);
    while (count < max_events && g_wl.q_count > 0) {
        out_events[count++] = g_wl.queue[g_wl.q_head];
        g_wl.q_head = (g_wl.q_head + 1) % EVENT_QUEUE_CAP;
        g_wl.q_count--;
    }
    pthread_mutex_unlock(&g_wl.queue_lock);
    return count;
}

/* ==================== Windows ==================== */

static int scale_dim(int logical, uint32_t scale_120) {
    if (logical < 1) logical = 1;
    if (scale_120 < 60) scale_120 = 120;
    if (g_wl.viewporter) {
        int phys = (int)(((int64_t)logical * (int64_t)scale_120 + 60) / 120);
        return phys < 1 ? 1 : phys;
    } else {
        int iscale = (int)((scale_120 + 60) / 120);
        if (iscale < 1) iscale = 1;
        return logical * iscale;
    }
}

static void apply_subsurface_scale(MwfWlEglSubsurface *sub);

static void update_subsurfaces_for_window(MwfWlWindow *win) {
    for (int i = 0; i < g_wl.subsurface_count; i++) {
        if (g_wl.subsurfaces[i]->parent_win == win) {
            apply_subsurface_scale(g_wl.subsurfaces[i]);
        }
    }
}

static void canvas_ensure(MwfWlWindow *win, int w, int h) {
    if (w < 1) w = 1;
    if (h < 1) h = 1;
    if (win->canvas_data && win->canvas_w == w && win->canvas_h == h) return;
    int stride = w * 4;
    size_t sz = (size_t)stride * (size_t)h;
    void *new_data = malloc(sz);
    if (!new_data) return;
    /* Fill with default WinForms light background (#FFF5F5F5) so uninitialized areas aren't black */
    uint32_t *px = (uint32_t *)new_data;
    size_t count = (size_t)w * (size_t)h;
    for (size_t i = 0; i < count; i++) px[i] = 0xFFF5F5F5u;
    if (win->canvas_data) {
        int copy_w = w < win->canvas_w ? w : win->canvas_w;
        int copy_h = h < win->canvas_h ? h : win->canvas_h;
        for (int row = 0; row < copy_h; row++) {
            memcpy((uint8_t *)new_data + (size_t)row * (size_t)stride,
                   (uint8_t *)win->canvas_data + (size_t)row * (size_t)win->canvas_stride,
                   (size_t)copy_w * 4);
        }
        free(win->canvas_data);
    }
    win->canvas_data = new_data;
    win->canvas_w = w;
    win->canvas_h = h;
    win->canvas_stride = stride;
}

static void xdg_surface_configure(void *data, struct xdg_surface *xs, uint32_t serial) {
    MwfWlWindow *win = (MwfWlWindow *)data;
    xdg_surface_ack_configure(xs, serial);
    win->configured = 1;

    int new_w = win->pending_width > 0 ? win->pending_width : win->width;
    int new_h = win->pending_height > 0 ? win->pending_height : win->height;
    if (new_w < 1) new_w = 1;
    if (new_h < 1) new_h = 1;

    if (new_w != win->width || new_h != win->height) {
        win->width = new_w;
        win->height = new_h;
        canvas_ensure(win, scale_dim(new_w, win->scale_120), scale_dim(new_h, win->scale_120));
    }

    MwfWlEvent ev = {0};
    ev.type = MWF_WL_EVENT_CONFIGURE;
    ev.hwnd_id = win->hwnd_id;
    ev.x = new_w;
    ev.y = new_h;
    ev.state = win->pending_states;
    if (win->is_popup) {
        ev.axis_v = win->actual_x;
        ev.axis_h = win->actual_y;
    }
    push_event(&ev);
}

static const struct xdg_surface_listener xdg_surface_listener = {
    .configure = xdg_surface_configure,
};

static void xdg_toplevel_configure(void *data, struct xdg_toplevel *tl,
                                   int32_t width, int32_t height, struct wl_array *states) {
    (void)tl;
    MwfWlWindow *win = (MwfWlWindow *)data;
    win->pending_width = width;
    win->pending_height = height;
    int st = 0;
    uint32_t *s;
    wl_array_for_each(s, states) {
        if (*s == XDG_TOPLEVEL_STATE_MAXIMIZED) st |= MWF_WL_STATE_MAXIMIZED;
        else if (*s == XDG_TOPLEVEL_STATE_FULLSCREEN) st |= MWF_WL_STATE_FULLSCREEN;
        else if (*s == XDG_TOPLEVEL_STATE_RESIZING) st |= MWF_WL_STATE_RESIZING;
        else if (*s == XDG_TOPLEVEL_STATE_ACTIVATED) st |= MWF_WL_STATE_ACTIVATED;
    }
    win->pending_states = st;
}

static void xdg_toplevel_close(void *data, struct xdg_toplevel *tl) {
    (void)tl;
    MwfWlWindow *win = (MwfWlWindow *)data;
    MwfWlEvent ev = {0};
    ev.type = MWF_WL_EVENT_CLOSE;
    ev.hwnd_id = win->hwnd_id;
    push_event(&ev);
}

static void xdg_toplevel_configure_bounds(void *d, struct xdg_toplevel *tl, int32_t w, int32_t h) {
    (void)d; (void)tl; (void)w; (void)h;
}

static void xdg_toplevel_wm_capabilities(void *d, struct xdg_toplevel *tl, struct wl_array *caps) {
    (void)d; (void)tl; (void)caps;
}

static const struct xdg_toplevel_listener xdg_toplevel_listener = {
    .configure = xdg_toplevel_configure,
    .close = xdg_toplevel_close,
    .configure_bounds = xdg_toplevel_configure_bounds,
    .wm_capabilities = xdg_toplevel_wm_capabilities,
};

static void xdg_popup_configure(void *data, struct xdg_popup *popup,
                                int32_t x, int32_t y, int32_t w, int32_t h) {
    (void)popup;
    MwfWlWindow *win = (MwfWlWindow *)data;
    win->actual_x = x;
    win->actual_y = y;
    if (w > 0) win->pending_width = w;
    if (h > 0) win->pending_height = h;
}

static void xdg_popup_done(void *data, struct xdg_popup *popup) {
    (void)popup;
    MwfWlWindow *win = (MwfWlWindow *)data;
    MwfWlEvent ev = {0};
    ev.type = MWF_WL_EVENT_POPUP_DONE;
    ev.hwnd_id = win->hwnd_id;
    push_event(&ev);
}

static void xdg_popup_repositioned(void *data, struct xdg_popup *popup, uint32_t token) {
    (void)data; (void)popup; (void)token;
}

static const struct xdg_popup_listener xdg_popup_listener = {
    .configure = xdg_popup_configure,
    .popup_done = xdg_popup_done,
    .repositioned = xdg_popup_repositioned,
};

static void decoration_configure(void *data, struct zxdg_toplevel_decoration_v1 *dec, uint32_t mode) {
    (void)data; (void)dec; (void)mode;
}

static const struct zxdg_toplevel_decoration_v1_listener decoration_listener = {
    .configure = decoration_configure,
};

static void fractional_scale_preferred_scale(void *data, struct wp_fractional_scale_v1 *fs, uint32_t scale) {
    (void)fs;
    MwfWlWindow *win = (MwfWlWindow *)data;
    if (!win || scale == 0) return;
    if (scale < 60) scale = 60;
    if (!win->is_popup) {
        g_wl.default_scale_120 = scale;
    }
    if (win->scale_120 == scale) return;
    win->scale_120 = scale;
    canvas_ensure(win, scale_dim(win->width, scale), scale_dim(win->height, scale));
    update_subsurfaces_for_window(win);

    MwfWlEvent ev = {0};
    ev.type = MWF_WL_EVENT_SCALE;
    ev.hwnd_id = win->hwnd_id;
    ev.state = (int32_t)scale;
    ev.x = win->width;
    ev.y = win->height;
    push_event(&ev);
}

static const struct wp_fractional_scale_v1_listener fractional_scale_listener = {
    .preferred_scale = fractional_scale_preferred_scale,
};

static struct xdg_positioner *build_popup_positioner(MwfWlWindow *win) {
    struct xdg_positioner *pos = xdg_wm_base_create_positioner(g_wl.wm_base);
    int w = win->width > 0 ? win->width : 1;
    int h = win->height > 0 ? win->height : 1;
    xdg_positioner_set_size(pos, w, h);
    /* Keep anchor_rect strictly inside parent (0,0,1,1) and use offset for arbitrary popup_x/popup_y */
    xdg_positioner_set_anchor_rect(pos, 0, 0, 1, 1);
    xdg_positioner_set_offset(pos, win->popup_x, win->popup_y);
    xdg_positioner_set_anchor(pos, XDG_POSITIONER_ANCHOR_TOP_LEFT);
    xdg_positioner_set_gravity(pos, XDG_POSITIONER_GRAVITY_BOTTOM_RIGHT);
    xdg_positioner_set_constraint_adjustment(pos,
        XDG_POSITIONER_CONSTRAINT_ADJUSTMENT_SLIDE_X |
        XDG_POSITIONER_CONSTRAINT_ADJUSTMENT_SLIDE_Y |
        XDG_POSITIONER_CONSTRAINT_ADJUSTMENT_FLIP_X |
        XDG_POSITIONER_CONSTRAINT_ADJUSTMENT_FLIP_Y);
    if (g_wl.wm_base_version >= 3) {
        xdg_positioner_set_reactive(pos);
    }
    return pos;
}

static MwfWlWindow *find_fallback_popup_parent(MwfWlWindow *self) {
    if (g_wl.pointer_focus && g_wl.pointer_focus != self && g_wl.pointer_focus->xdg_surface) {
        return g_wl.pointer_focus;
    }
    if (g_wl.keyboard_focus && g_wl.keyboard_focus != self && g_wl.keyboard_focus->xdg_surface) {
        return g_wl.keyboard_focus;
    }
    for (int i = g_wl.window_count - 1; i >= 0; i--) {
        MwfWlWindow *w = g_wl.windows[i];
        if (w != self && !w->is_popup && w->xdg_surface) return w;
    }
    return NULL;
}

static void create_xdg_role(MwfWlWindow *win) {
    if (win->xdg_surface) return;

    if (win->is_popup) {
        if (!win->parent_win || win->parent_win == win || !win->parent_win->xdg_surface) {
            win->parent_win = find_fallback_popup_parent(win);
        }
        /* Never turn a popup menu/tooltip into a separate xdg_toplevel window */
        if (!win->parent_win || !win->parent_win->xdg_surface) {
            return;
        }
    }

    win->xdg_surface = xdg_wm_base_get_xdg_surface(g_wl.wm_base, win->surface);
    xdg_surface_add_listener(win->xdg_surface, &xdg_surface_listener, win);

    if (win->is_popup) {
        struct xdg_positioner *pos = build_popup_positioner(win);
        win->xdg_popup = xdg_surface_get_popup(win->xdg_surface, win->parent_win->xdg_surface, pos);
        xdg_positioner_destroy(pos);
        xdg_popup_add_listener(win->xdg_popup, &xdg_popup_listener, win);
    } else {
        win->xdg_toplevel = xdg_surface_get_toplevel(win->xdg_surface);
        xdg_toplevel_add_listener(win->xdg_toplevel, &xdg_toplevel_listener, win);
        xdg_toplevel_set_app_id(win->xdg_toplevel, "EmuHawk");
        if (win->title) xdg_toplevel_set_title(win->xdg_toplevel, win->title);
        if (win->parent_win && win->parent_win->xdg_toplevel) {
            xdg_toplevel_set_parent(win->xdg_toplevel, win->parent_win->xdg_toplevel);
        }
        if (win->min_w > 0 || win->min_h > 0) {
            xdg_toplevel_set_min_size(win->xdg_toplevel, win->min_w, win->min_h);
        }
        if (win->max_w > 0 || win->max_h > 0) {
            xdg_toplevel_set_max_size(win->xdg_toplevel, win->max_w, win->max_h);
        }
        if (g_wl.decoration_mgr) {
            win->decoration = zxdg_decoration_manager_v1_get_toplevel_decoration(g_wl.decoration_mgr, win->xdg_toplevel);
            zxdg_toplevel_decoration_v1_add_listener(win->decoration, &decoration_listener, win);
            zxdg_toplevel_decoration_v1_set_mode(
                win->decoration,
                win->has_decorations
                    ? ZXDG_TOPLEVEL_DECORATION_V1_MODE_SERVER_SIDE
                    : ZXDG_TOPLEVEL_DECORATION_V1_MODE_CLIENT_SIDE);
        }
    }

    win->configured = 0;
    wl_surface_commit(win->surface);
    /* Wait for initial xdg_surface.configure per xdg-shell spec */
    int guard = 0;
    while (!win->configured && guard++ < 64) {
        if (wl_display_roundtrip(g_wl.display) < 0) break;
    }
}

static void destroy_xdg_role(MwfWlWindow *win) {
    if (!win) return;
    /* Destroy child popups first (LIFO) to satisfy xdg-shell popup stack ordering */
    for (int i = 0; i < g_wl.window_count; i++) {
        MwfWlWindow *child = g_wl.windows[i];
        if (child != win && child->is_popup && child->parent_win == win && child->xdg_surface) {
            child->visible = 0;
            destroy_xdg_role(child);
        }
    }

    if (win->decoration) {
        zxdg_toplevel_decoration_v1_destroy(win->decoration);
        win->decoration = NULL;
    }
    if (win->xdg_popup) {
        xdg_popup_destroy(win->xdg_popup);
        win->xdg_popup = NULL;
    }
    if (win->xdg_toplevel) {
        xdg_toplevel_destroy(win->xdg_toplevel);
        win->xdg_toplevel = NULL;
    }
    if (win->xdg_surface) {
        xdg_surface_destroy(win->xdg_surface);
        win->xdg_surface = NULL;
    }
    win->configured = 0;
    if (win->surface) {
        wl_surface_attach(win->surface, NULL, 0, 0);
        wl_surface_commit(win->surface);
        wl_display_flush(g_wl.display);
    }
}

MwfWlWindow *mwf_wl_window_create(
    uint64_t hwnd_id,
    int width,
    int height,
    int is_popup,
    MwfWlWindow *parent_win,
    int popup_x,
    int popup_y,
    int has_decorations) {
    if (!g_wl.initialized) return NULL;
    if (width < 1) width = 1;
    if (height < 1) height = 1;

    MwfWlWindow *win = (MwfWlWindow *)calloc(1, sizeof(MwfWlWindow));
    if (!win) return NULL;
    win->hwnd_id = hwnd_id;
    win->width = width;
    win->height = height;
    win->is_popup = is_popup;
    win->parent_win = parent_win;
    win->popup_x = popup_x;
    win->popup_y = popup_y;
    win->has_decorations = has_decorations;
    win->scale_120 = (parent_win && parent_win->scale_120 >= 60)
        ? parent_win->scale_120
        : (g_wl.default_scale_120 >= 60 ? g_wl.default_scale_120 : 120);

    win->surface = wl_compositor_create_surface(g_wl.compositor);
    if (g_wl.viewporter) {
        win->viewport = wp_viewporter_get_viewport(g_wl.viewporter, win->surface);
    }
    if (g_wl.fractional_scale_mgr) {
        win->fractional_scale = wp_fractional_scale_manager_v1_get_fractional_scale(
            g_wl.fractional_scale_mgr, win->surface);
        wp_fractional_scale_v1_add_listener(win->fractional_scale, &fractional_scale_listener, win);
    }
    canvas_ensure(win, scale_dim(width, win->scale_120), scale_dim(height, win->scale_120));

    if (g_wl.window_count < MAX_WINDOWS) {
        g_wl.windows[g_wl.window_count++] = win;
    }
    return win;
}

void mwf_wl_window_destroy(MwfWlWindow *win) {
    if (!win) return;
    if (g_wl.pointer_focus == win) g_wl.pointer_focus = NULL;
    if (g_wl.keyboard_focus == win) g_wl.keyboard_focus = NULL;

    for (int i = 0; i < g_wl.window_count; i++) {
        if (g_wl.windows[i] == win) {
            g_wl.windows[i] = g_wl.windows[--g_wl.window_count];
            break;
        }
    }
    destroy_xdg_role(win);
    shm_buf_destroy(&win->bufs[0]);
    shm_buf_destroy(&win->bufs[1]);
    free(win->canvas_data);
    win->canvas_data = NULL;
    if (win->fractional_scale) {
        wp_fractional_scale_v1_destroy(win->fractional_scale);
        win->fractional_scale = NULL;
    }
    if (win->viewport) {
        wp_viewport_destroy(win->viewport);
        win->viewport = NULL;
    }
    if (win->surface) {
        wl_surface_destroy(win->surface);
        win->surface = NULL;
    }
    free(win->title);
    free(win);
    if (g_wl.display) wl_display_flush(g_wl.display);
}

void mwf_wl_window_set_visible(MwfWlWindow *win, int visible) {
    if (!win || !g_wl.initialized) return;
    if (visible && !win->visible) {
        win->visible = 1;
        create_xdg_role(win);
    } else if (!visible && win->visible) {
        win->visible = 0;
        destroy_xdg_role(win);
    }
}

void mwf_wl_window_set_title(MwfWlWindow *win, const char *title) {
    if (!win) return;
    free(win->title);
    win->title = title ? strdup(title) : NULL;
    if (win->xdg_toplevel && win->title) {
        xdg_toplevel_set_title(win->xdg_toplevel, win->title);
        wl_display_flush(g_wl.display);
    }
}

void mwf_wl_window_set_parent(MwfWlWindow *win, MwfWlWindow *parent_win) {
    if (!win) return;
    win->parent_win = parent_win;
    if (win->xdg_toplevel) {
        xdg_toplevel_set_parent(win->xdg_toplevel, (parent_win && parent_win->xdg_toplevel) ? parent_win->xdg_toplevel : NULL);
        wl_display_flush(g_wl.display);
    }
}

static void reposition_popup_if_visible(MwfWlWindow *win) {
    if (!win || !win->is_popup || !win->xdg_popup || !g_wl.display) return;
    if (g_wl.wm_base_version >= 3) {
        struct xdg_positioner *pos = build_popup_positioner(win);
        xdg_popup_reposition(win->xdg_popup, pos, ++win->reposition_token);
        xdg_positioner_destroy(pos);
        wl_display_flush(g_wl.display);
    }
}

void mwf_wl_window_set_popup_pos(MwfWlWindow *win, MwfWlWindow *parent_win, int popup_x, int popup_y) {
    if (!win) return;
    int parent_changed = (parent_win && parent_win != win->parent_win);
    int pos_changed = (win->popup_x != popup_x || win->popup_y != popup_y);
    if (parent_win) {
        win->parent_win = parent_win;
        if (parent_win->scale_120 >= 60 && win->scale_120 != parent_win->scale_120) {
            win->scale_120 = parent_win->scale_120;
            canvas_ensure(win, scale_dim(win->width, win->scale_120), scale_dim(win->height, win->scale_120));
        }
    }
    win->popup_x = popup_x;
    win->popup_y = popup_y;
    if (win->visible && win->is_popup) {
        if (parent_changed && win->xdg_surface) {
            destroy_xdg_role(win);
            create_xdg_role(win);
            if (win->configured) mwf_wl_window_present(win, 0, 0, win->width, win->height);
        } else if (pos_changed && win->xdg_popup) {
            reposition_popup_if_visible(win);
        }
    }
}

void mwf_wl_window_set_min_max(MwfWlWindow *win, int min_w, int min_h, int max_w, int max_h) {
    if (!win) return;
    if (min_w < 0) min_w = 0;
    if (min_h < 0) min_h = 0;
    if (max_w < 0) max_w = 0;
    if (max_h < 0) max_h = 0;
    win->min_w = min_w;
    win->min_h = min_h;
    win->max_w = max_w;
    win->max_h = max_h;
    if (win->xdg_toplevel) {
        xdg_toplevel_set_min_size(win->xdg_toplevel, min_w, min_h);
        xdg_toplevel_set_max_size(win->xdg_toplevel, max_w, max_h);
        wl_display_flush(g_wl.display);
    }
}

void mwf_wl_window_set_state(MwfWlWindow *win, int state) {
    if (!win || !win->xdg_toplevel) return;
    if (state == 1) {
        xdg_toplevel_set_minimized(win->xdg_toplevel);
    } else if (state == 2) {
        xdg_toplevel_set_maximized(win->xdg_toplevel);
    } else {
        xdg_toplevel_unset_maximized(win->xdg_toplevel);
    }
    wl_display_flush(g_wl.display);
}

void mwf_wl_window_resize(MwfWlWindow *win, int width, int height) {
    if (!win) return;
    if (width < 1) width = 1;
    if (height < 1) height = 1;
    if (win->width == width && win->height == height) return;
    win->width = width;
    win->height = height;
    canvas_ensure(win, scale_dim(width, win->scale_120), scale_dim(height, win->scale_120));
    if (win->visible && win->is_popup && win->xdg_popup) {
        reposition_popup_if_visible(win);
    }
}

void mwf_wl_window_begin_move(MwfWlWindow *win) {
    if (!win || !win->xdg_toplevel || !g_wl.seat) return;
    xdg_toplevel_move(win->xdg_toplevel, g_wl.seat, g_wl.last_serial);
    wl_display_flush(g_wl.display);
}

void mwf_wl_window_begin_resize(MwfWlWindow *win, uint32_t edges) {
    if (!win || !win->xdg_toplevel || !g_wl.seat) return;
    xdg_toplevel_resize(win->xdg_toplevel, g_wl.seat, g_wl.last_serial, edges);
    wl_display_flush(g_wl.display);
}

void *mwf_wl_window_get_buffer(MwfWlWindow *win, int *out_w, int *out_h, int *out_stride) {
    if (!win) return NULL;
    canvas_ensure(win, scale_dim(win->width, win->scale_120), scale_dim(win->height, win->scale_120));
    if (!win->canvas_data) return NULL;
    if (out_w) *out_w = win->canvas_w;
    if (out_h) *out_h = win->canvas_h;
    if (out_stride) *out_stride = win->canvas_stride;
    return win->canvas_data;
}

void mwf_wl_window_present(MwfWlWindow *win, int x, int y, int w, int h) {
    if (!win || !win->visible || !win->configured || !win->surface) return;
    canvas_ensure(win, scale_dim(win->width, win->scale_120), scale_dim(win->height, win->scale_120));
    if (!win->canvas_data) return;

    /* Pick a free double-buffer slot so we never overwrite a wl_buffer owned by the compositor */
    int idx = !win->bufs[0].busy ? 0 : (!win->bufs[1].busy ? 1 : (win->current_buf ^ 1));
    struct MwfWlShmBuf *b = &win->bufs[idx];
    if (!shm_buf_alloc(b, win->canvas_w, win->canvas_h)) return;
    win->current_buf = idx;

    memcpy(b->data, win->canvas_data, b->size);

    /* Always damage full buffer on swap so compositor texture is guaranteed fresh */
    (void)x; (void)y; (void)w; (void)h;
    if (win->viewport) {
        wl_surface_set_buffer_scale(win->surface, 1);
        wp_viewport_set_destination(win->viewport, win->width, win->height);
    } else {
        int iscale = (int)((win->scale_120 + 60) / 120);
        if (iscale < 1) iscale = 1;
        wl_surface_set_buffer_scale(win->surface, iscale);
    }
    if (win->xdg_surface) {
        xdg_surface_set_window_geometry(win->xdg_surface, 0, 0, win->width, win->height);
    }
    wl_surface_attach(win->surface, b->buffer, 0, 0);
    wl_surface_damage_buffer(win->surface, 0, 0, b->width, b->height);
    b->busy = 1;
    wl_surface_commit(win->surface);
    wl_display_flush(g_wl.display);
}

int mwf_wl_window_get_size(MwfWlWindow *win, int *out_w, int *out_h) {
    if (!win) return 0;
    if (out_w) *out_w = win->width;
    if (out_h) *out_h = win->height;
    return 1;
}

uint32_t mwf_wl_window_get_scale_120(MwfWlWindow *win) {
    if (!win) return g_wl.default_scale_120 >= 60 ? g_wl.default_scale_120 : 120;
    return win->scale_120 >= 60 ? win->scale_120 : 120;
}

/* ==================== Cursors & Clipboard ==================== */

void mwf_wl_set_cursor(int shape_id) {
    g_wl.cursor_shape = shape_id;
    apply_cursor();
    if (g_wl.display) wl_display_flush(g_wl.display);
}

void mwf_wl_set_pointer_hidden(int hidden) {
    g_wl.pointer_hidden = hidden ? 1 : 0;
    apply_cursor();
    if (g_wl.display) wl_display_flush(g_wl.display);
}

void mwf_wl_clipboard_set_text(const char *utf8) {
    if (!g_wl.initialized || !g_wl.data_device_mgr || !g_wl.data_device) return;
    free(g_wl.clipboard_text);
    g_wl.clipboard_text = utf8 ? strdup(utf8) : strdup("");

    if (g_wl.clipboard_source) {
        wl_data_source_destroy(g_wl.clipboard_source);
        g_wl.clipboard_source = NULL;
    }
    g_wl.clipboard_source = wl_data_device_manager_create_data_source(g_wl.data_device_mgr);
    wl_data_source_add_listener(g_wl.clipboard_source, &data_source_listener, NULL);
    wl_data_source_offer(g_wl.clipboard_source, "text/plain;charset=utf-8");
    wl_data_source_offer(g_wl.clipboard_source, "UTF8_STRING");
    wl_data_source_offer(g_wl.clipboard_source, "text/plain");
    wl_data_device_set_selection(g_wl.data_device, g_wl.clipboard_source, g_wl.last_serial);
    wl_display_flush(g_wl.display);
}

int mwf_wl_clipboard_get_text(char *out_buf, int max_len) {
    if (!out_buf || max_len <= 0) return -1;
    if (g_wl.clipboard_source && g_wl.clipboard_text) {
        int n = (int)strlen(g_wl.clipboard_text);
        if (n >= max_len) n = max_len - 1;
        memcpy(out_buf, g_wl.clipboard_text, (size_t)n);
        out_buf[n] = '\0';
        return n;
    }
    if (!g_wl.clipboard_offer || !g_wl.display) return -1;
    int fds[2];
    if (pipe2(fds, O_CLOEXEC) != 0) return -1;
    wl_data_offer_receive(g_wl.clipboard_offer, "text/plain;charset=utf-8", fds[1]);
    close(fds[1]);
    wl_display_flush(g_wl.display);

    int total = 0;
    struct pollfd pfd = { .fd = fds[0], .events = POLLIN };
    while (total < max_len - 1) {
        if (poll(&pfd, 1, 200) <= 0) break;
        ssize_t n = read(fds[0], out_buf + total, (size_t)(max_len - 1 - total));
        if (n <= 0) break;
        total += (int)n;
    }
    close(fds[0]);
    out_buf[total] = '\0';
    return total;
}

/* ==================== Control Geometry & EGL Subsurface Bridge ==================== */

static void apply_subsurface_scale(MwfWlEglSubsurface *sub) {
    if (!sub || !sub->surface) return;
    uint32_t s = (sub->parent_win && sub->parent_win->scale_120 >= 60)
        ? sub->parent_win->scale_120
        : (g_wl.default_scale_120 >= 60 ? g_wl.default_scale_120 : 120);
    sub->scale_120 = s;
    int pw = scale_dim(sub->w, s);
    int ph = scale_dim(sub->h, s);
    if (sub->viewport) {
        wl_surface_set_buffer_scale(sub->surface, 1);
        wp_viewport_set_destination(sub->viewport, sub->w > 0 ? sub->w : 1, sub->h > 0 ? sub->h : 1);
    } else {
        int iscale = (int)((s + 60) / 120);
        if (iscale < 1) iscale = 1;
        wl_surface_set_buffer_scale(sub->surface, iscale);
    }
    if (sub->egl_window && (sub->phys_w != pw || sub->phys_h != ph)) {
        sub->phys_w = pw;
        sub->phys_h = ph;
        wl_egl_window_resize(sub->egl_window, pw, ph, 0, 0);
    }
}

static void attach_subsurface_to_parent(MwfWlEglSubsurface *sub, uint64_t toplevel_hwnd_id) {
    MwfWlWindow *parent = toplevel_hwnd_id ? find_window_by_hwnd(toplevel_hwnd_id) : NULL;
    if (sub->parent_win == parent && sub->subsurface != NULL) return;
    if (sub->subsurface) {
        wl_subsurface_destroy(sub->subsurface);
        sub->subsurface = NULL;
    }
    sub->toplevel_hwnd_id = toplevel_hwnd_id;
    sub->parent_win = parent;
    apply_subsurface_scale(sub);
    if (parent && parent->surface && g_wl.subcompositor && sub->surface) {
        sub->subsurface = wl_subcompositor_get_subsurface(g_wl.subcompositor, sub->surface, parent->surface);
        wl_subsurface_set_desync(sub->subsurface);
        wl_subsurface_set_position(sub->subsurface, sub->x, sub->y);
        wl_subsurface_place_above(sub->subsurface, parent->surface);
        wl_surface_commit(parent->surface);
        wl_display_flush(g_wl.display);
    }
}

void mwf_wl_register_control_geometry(uint64_t control_hwnd_id, uint64_t toplevel_hwnd_id,
                                      int x, int y, int w, int h, int visible) {
    pthread_mutex_lock(&g_wl.geom_lock);
    int free_idx = -1;
    for (int i = 0; i < MAX_CTRL_GEOM; i++) {
        if (g_wl.ctrl_geoms[i].in_use && g_wl.ctrl_geoms[i].control_hwnd_id == control_hwnd_id) {
            g_wl.ctrl_geoms[i].toplevel_hwnd_id = toplevel_hwnd_id;
            g_wl.ctrl_geoms[i].x = x;
            g_wl.ctrl_geoms[i].y = y;
            g_wl.ctrl_geoms[i].w = w;
            g_wl.ctrl_geoms[i].h = h;
            g_wl.ctrl_geoms[i].visible = visible;
            pthread_mutex_unlock(&g_wl.geom_lock);
            for (int j = 0; j < g_wl.subsurface_count; j++) {
                if (g_wl.subsurfaces[j]->control_hwnd_id == control_hwnd_id) {
                    attach_subsurface_to_parent(g_wl.subsurfaces[j], toplevel_hwnd_id);
                }
            }
            mwf_wl_egl_update_bounds(control_hwnd_id, x, y, w, h, visible);
            return;
        }
        if (!g_wl.ctrl_geoms[i].in_use && free_idx < 0) free_idx = i;
    }
    if (free_idx >= 0) {
        g_wl.ctrl_geoms[free_idx].in_use = 1;
        g_wl.ctrl_geoms[free_idx].control_hwnd_id = control_hwnd_id;
        g_wl.ctrl_geoms[free_idx].toplevel_hwnd_id = toplevel_hwnd_id;
        g_wl.ctrl_geoms[free_idx].x = x;
        g_wl.ctrl_geoms[free_idx].y = y;
        g_wl.ctrl_geoms[free_idx].w = w;
        g_wl.ctrl_geoms[free_idx].h = h;
        g_wl.ctrl_geoms[free_idx].visible = visible;
    }
    pthread_mutex_unlock(&g_wl.geom_lock);
    for (int j = 0; j < g_wl.subsurface_count; j++) {
        if (g_wl.subsurfaces[j]->control_hwnd_id == control_hwnd_id) {
            attach_subsurface_to_parent(g_wl.subsurfaces[j], toplevel_hwnd_id);
        }
    }
    mwf_wl_egl_update_bounds(control_hwnd_id, x, y, w, h, visible);
}

void mwf_wl_unregister_control_geometry(uint64_t control_hwnd_id) {
    pthread_mutex_lock(&g_wl.geom_lock);
    for (int i = 0; i < MAX_CTRL_GEOM; i++) {
        if (g_wl.ctrl_geoms[i].in_use && g_wl.ctrl_geoms[i].control_hwnd_id == control_hwnd_id) {
            g_wl.ctrl_geoms[i].in_use = 0;
            break;
        }
    }
    pthread_mutex_unlock(&g_wl.geom_lock);
}

int mwf_wl_egl_find_toplevel(uint64_t control_hwnd_id, uint64_t *out_toplevel_id,
                             int *out_x, int *out_y, int *out_w, int *out_h) {
    pthread_mutex_lock(&g_wl.geom_lock);
    for (int i = 0; i < MAX_CTRL_GEOM; i++) {
        if (g_wl.ctrl_geoms[i].in_use && g_wl.ctrl_geoms[i].control_hwnd_id == control_hwnd_id) {
            if (out_toplevel_id) *out_toplevel_id = g_wl.ctrl_geoms[i].toplevel_hwnd_id;
            if (out_x) *out_x = g_wl.ctrl_geoms[i].x;
            if (out_y) *out_y = g_wl.ctrl_geoms[i].y;
            if (out_w) *out_w = g_wl.ctrl_geoms[i].w;
            if (out_h) *out_h = g_wl.ctrl_geoms[i].h;
            pthread_mutex_unlock(&g_wl.geom_lock);
            return 1;
        }
    }
    pthread_mutex_unlock(&g_wl.geom_lock);
    return 0;
}

int mwf_wl_egl_get_physical_size(uint64_t control_hwnd_id, int *out_w, int *out_h, uint32_t *out_scale_120) {
    for (int i = 0; i < g_wl.subsurface_count; i++) {
        MwfWlEglSubsurface *sub = g_wl.subsurfaces[i];
        if (sub->control_hwnd_id == control_hwnd_id) {
            uint32_t s = sub->scale_120 >= 60 ? sub->scale_120 : 120;
            if (out_w) *out_w = sub->phys_w > 0 ? sub->phys_w : scale_dim(sub->w, s);
            if (out_h) *out_h = sub->phys_h > 0 ? sub->phys_h : scale_dim(sub->h, s);
            if (out_scale_120) *out_scale_120 = s;
            return 1;
        }
    }
    pthread_mutex_lock(&g_wl.geom_lock);
    for (int i = 0; i < MAX_CTRL_GEOM; i++) {
        if (g_wl.ctrl_geoms[i].in_use && g_wl.ctrl_geoms[i].control_hwnd_id == control_hwnd_id) {
            MwfWlWindow *parent = find_window_by_hwnd(g_wl.ctrl_geoms[i].toplevel_hwnd_id);
            uint32_t s = (parent && parent->scale_120 >= 60)
                ? parent->scale_120
                : (g_wl.default_scale_120 >= 60 ? g_wl.default_scale_120 : 120);
            if (out_w) *out_w = scale_dim(g_wl.ctrl_geoms[i].w, s);
            if (out_h) *out_h = scale_dim(g_wl.ctrl_geoms[i].h, s);
            if (out_scale_120) *out_scale_120 = s;
            pthread_mutex_unlock(&g_wl.geom_lock);
            return 1;
        }
    }
    pthread_mutex_unlock(&g_wl.geom_lock);
    return 0;
}

MwfWlEglSubsurface *mwf_wl_egl_create(
    uint64_t toplevel_hwnd_id,
    uint64_t control_hwnd_id,
    int x, int y, int width, int height) {
    if (!g_wl.initialized || !g_wl.compositor || !g_wl.subcompositor) return NULL;
    if (width < 1) width = 1;
    if (height < 1) height = 1;

    MwfWlEglSubsurface *sub = (MwfWlEglSubsurface *)calloc(1, sizeof(MwfWlEglSubsurface));
    if (!sub) return NULL;
    sub->control_hwnd_id = control_hwnd_id;
    sub->x = x;
    sub->y = y;
    sub->w = width;
    sub->h = height;
    sub->visible = 1;

    MwfWlWindow *parent = toplevel_hwnd_id ? find_window_by_hwnd(toplevel_hwnd_id) : NULL;
    sub->scale_120 = (parent && parent->scale_120 >= 60)
        ? parent->scale_120
        : (g_wl.default_scale_120 >= 60 ? g_wl.default_scale_120 : 120);
    sub->phys_w = scale_dim(width, sub->scale_120);
    sub->phys_h = scale_dim(height, sub->scale_120);

    sub->surface = wl_compositor_create_surface(g_wl.compositor);
    if (g_wl.viewporter) {
        sub->viewport = wp_viewporter_get_viewport(g_wl.viewporter, sub->surface);
    }
    /* Empty input region so clicks pass through to parent WinForms window for hit-testing */
    struct wl_region *empty = wl_compositor_create_region(g_wl.compositor);
    wl_surface_set_input_region(sub->surface, empty);
    wl_region_destroy(empty);

    sub->egl_window = wl_egl_window_create(sub->surface, sub->phys_w, sub->phys_h);
    apply_subsurface_scale(sub);
    attach_subsurface_to_parent(sub, toplevel_hwnd_id);
    wl_display_flush(g_wl.display);

    if (g_wl.subsurface_count < MAX_SUBSURFACES) {
        g_wl.subsurfaces[g_wl.subsurface_count++] = sub;
    }
    return sub;
}

void *mwf_wl_egl_get_native_window(MwfWlEglSubsurface *sub) {
    return sub ? sub->egl_window : NULL;
}

void mwf_wl_egl_update_bounds(uint64_t control_hwnd_id, int x, int y, int width, int height, int visible) {
    if (!g_wl.initialized) return;
    if (width < 1) width = 1;
    if (height < 1) height = 1;
    for (int i = 0; i < g_wl.subsurface_count; i++) {
        MwfWlEglSubsurface *sub = g_wl.subsurfaces[i];
        if (sub->control_hwnd_id != control_hwnd_id) continue;
        sub->x = x;
        sub->y = y;
        sub->w = width;
        sub->h = height;
        sub->visible = visible;
        if (sub->subsurface) {
            wl_subsurface_set_position(sub->subsurface, x, y);
        }
        apply_subsurface_scale(sub);
        if (!visible && sub->surface) {
            wl_surface_attach(sub->surface, NULL, 0, 0);
            wl_surface_commit(sub->surface);
        }
        if (sub->parent_win && sub->parent_win->surface) {
            wl_surface_commit(sub->parent_win->surface);
        }
        wl_display_flush(g_wl.display);
    }
}

void mwf_wl_egl_destroy(MwfWlEglSubsurface *sub) {
    if (!sub) return;
    for (int i = 0; i < g_wl.subsurface_count; i++) {
        if (g_wl.subsurfaces[i] == sub) {
            g_wl.subsurfaces[i] = g_wl.subsurfaces[--g_wl.subsurface_count];
            break;
        }
    }
    if (sub->egl_window) wl_egl_window_destroy(sub->egl_window);
    if (sub->subsurface) wl_subsurface_destroy(sub->subsurface);
    if (sub->viewport) wp_viewport_destroy(sub->viewport);
    if (sub->surface) wl_surface_destroy(sub->surface);
    free(sub);
    if (g_wl.display) wl_display_flush(g_wl.display);
}

/* ==================== BizHawk Raw Input Hooks ==================== */

void mwf_wl_get_key_bitmap(uint8_t out_keys[32]) {
    if (!out_keys) return;
    pthread_mutex_lock(&g_wl.input_lock);
    memcpy(out_keys, g_wl.key_bitmap, 32);
    pthread_mutex_unlock(&g_wl.input_lock);
}

void mwf_wl_consume_relative_mouse(double *out_dx, double *out_dy) {
    pthread_mutex_lock(&g_wl.input_lock);
    if (out_dx) *out_dx = g_wl.rel_dx;
    if (out_dy) *out_dy = g_wl.rel_dy;
    g_wl.rel_dx = 0.0;
    g_wl.rel_dy = 0.0;
    pthread_mutex_unlock(&g_wl.input_lock);
}
