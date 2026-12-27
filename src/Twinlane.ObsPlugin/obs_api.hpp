#pragma once
#include <cstdint>
#include <cstddef>
#include <windows.h>

// Définitions C ABI exactes de libobs (OBS Studio 30–33+).
// Résolution dynamique sur obs.dll déjà chargé dans le processus OBS :
// aucune dépendance de lien vers le SDK OBS.

#define OBS_MAX_AV_PLANES 8

#define OBS_LOG_ERROR   100
#define OBS_LOG_WARNING 200
#define OBS_LOG_INFO    300
#define OBS_LOG_DEBUG   400

#define OBS_SOURCE_VIDEO           (1u << 0)
#define OBS_SOURCE_AUDIO           (1u << 1)
#define OBS_SOURCE_CUSTOM_DRAW     (1u << 3)
#define OBS_SOURCE_DO_NOT_DUPLICATE (1u << 7)
#define OBS_SOURCE_SRGB            (1u << 15)

enum obs_source_type : int {
    OBS_SOURCE_TYPE_INPUT = 0,
    OBS_SOURCE_TYPE_FILTER = 1,
    OBS_SOURCE_TYPE_TRANSITION = 2,
    OBS_SOURCE_TYPE_SCENE = 3,
};

enum obs_icon_type : int {
    OBS_ICON_TYPE_UNKNOWN = 0,
    OBS_ICON_TYPE_IMAGE = 1,
    OBS_ICON_TYPE_COLOR = 2,
    OBS_ICON_TYPE_SLIDESHOW = 3,
    OBS_ICON_TYPE_AUDIO_INPUT = 4,
    OBS_ICON_TYPE_AUDIO_OUTPUT = 5,
    OBS_ICON_TYPE_DESKTOP_CAPTURE = 6,
    OBS_ICON_TYPE_WINDOW_CAPTURE = 7,
    OBS_ICON_TYPE_GAME_CAPTURE = 8,
};

enum obs_combo_type : int {
    OBS_COMBO_TYPE_INVALID = 0,
    OBS_COMBO_TYPE_EDITABLE = 1,
    OBS_COMBO_TYPE_LIST = 2,
    OBS_COMBO_TYPE_RADIO = 3,
};

enum obs_combo_format : int {
    OBS_COMBO_FORMAT_INVALID = 0,
    OBS_COMBO_FORMAT_INT = 1,
    OBS_COMBO_FORMAT_FLOAT = 2,
    OBS_COMBO_FORMAT_STRING = 3,
    OBS_COMBO_FORMAT_BOOL = 4,
};

enum obs_text_type : int {
    OBS_TEXT_DEFAULT = 0,
    OBS_TEXT_PASSWORD = 1,
    OBS_TEXT_MULTILINE = 2,
    OBS_TEXT_INFO = 3,
};

enum audio_format : int {
    AUDIO_FORMAT_UNKNOWN = 0,
    AUDIO_FORMAT_U8BIT = 1,
    AUDIO_FORMAT_16BIT = 2,
    AUDIO_FORMAT_32BIT = 3,
    AUDIO_FORMAT_FLOAT = 4,
};

enum speaker_layout : int {
    SPEAKERS_UNKNOWN = 0,
    SPEAKERS_MONO = 1,
    SPEAKERS_STEREO = 2,
};

enum gs_color_space : int {
    GS_CS_SRGB = 0,
    GS_CS_SRGB_16F = 1,
    GS_CS_709_EXTENDED = 2,
    GS_CS_709_SCRGB = 3,
};

enum gs_color_format : int {
    GS_UNKNOWN = 0,
    GS_A8 = 1,
    GS_R8 = 2,
    GS_RGBA = 3,
    GS_BGRX = 4,
    GS_BGRA = 5,
};

struct obs_module_t;
struct obs_source_t;
struct obs_data_t;
struct obs_properties_t;
struct obs_property_t;
struct gs_effect_t;
struct gs_eparam_t;
struct gs_texture_t;
struct obs_source_frame;
struct obs_audio_data;
struct obs_mouse_event;
struct obs_key_event;
struct obs_source_audio_mix;
struct audio_output_data;
struct obs_missing_files_t;

typedef void (*obs_source_enum_proc_t)(obs_source_t *parent, obs_source_t *child, void *param);
typedef bool (*obs_property_clicked_t)(obs_properties_t *props, obs_property_t *property, void *data);
typedef bool (*obs_property_modified_t)(obs_properties_t *props, obs_property_t *property, obs_data_t *settings);

struct obs_source_audio {
    const uint8_t *data[OBS_MAX_AV_PLANES];
    uint32_t frames;
    enum speaker_layout speakers;
    enum audio_format format;
    uint32_t samples_per_sec;
    uint64_t timestamp;
};

// Ordre strict des champs vérifié sur libobs/obs-source.h (OBS 33.0.3).
struct obs_source_info {
    const char *id;
    enum obs_source_type type;
    uint32_t output_flags;
    const char *(*get_name)(void *type_data);
    void *(*create)(obs_data_t *settings, obs_source_t *source);
    void (*destroy)(void *data);
    uint32_t (*get_width)(void *data);
    uint32_t (*get_height)(void *data);
    void (*get_defaults)(obs_data_t *settings);
    obs_properties_t *(*get_properties)(void *data);
    void (*update)(void *data, obs_data_t *settings);
    void (*activate)(void *data);
    void (*deactivate)(void *data);
    void (*show)(void *data);
    void (*hide)(void *data);
    void (*video_tick)(void *data, float seconds);
    void (*video_render)(void *data, gs_effect_t *effect);
    struct obs_source_frame *(*filter_video)(void *data, struct obs_source_frame *frame);
    struct obs_audio_data *(*filter_audio)(void *data, struct obs_audio_data *audio);
    void (*enum_active_sources)(void *data, obs_source_enum_proc_t enum_callback, void *param);
    void (*save)(void *data, obs_data_t *settings);
    void (*load)(void *data, obs_data_t *settings);
    void (*mouse_click)(void *data, const struct obs_mouse_event *event, int32_t type, bool mouse_up, uint32_t click_count);
    void (*mouse_move)(void *data, const struct obs_mouse_event *event, bool mouse_leave);
    void (*mouse_wheel)(void *data, const struct obs_mouse_event *event, int x_delta, int y_delta);
    void (*focus)(void *data, bool focus);
    void (*key_click)(void *data, const struct obs_key_event *event, bool key_up);
    void (*filter_remove)(void *data, obs_source_t *source);
    void *type_data;
    void (*free_type_data)(void *type_data);
    bool (*audio_render)(void *data, uint64_t *ts_out, struct obs_source_audio_mix *audio_output, uint32_t mixers, size_t channels, size_t sample_rate);
    void (*enum_all_sources)(void *data, obs_source_enum_proc_t enum_callback, void *param);
    void (*transition_start)(void *data);
    void (*transition_stop)(void *data);
    void (*get_defaults2)(void *type_data, obs_data_t *settings);
    obs_properties_t *(*get_properties2)(void *data, void *type_data);
    bool (*audio_mix)(void *data, uint64_t *ts_out, struct audio_output_data *audio_output, size_t channels, size_t sample_rate);
    enum obs_icon_type icon_type;
    void (*media_play_pause)(void *data, bool pause);
    void (*media_restart)(void *data);
    void (*media_stop)(void *data);
    void (*media_next)(void *data);
    void (*media_previous)(void *data);
    int64_t (*media_get_duration)(void *data);
    int64_t (*media_get_time)(void *data);
    void (*media_set_time)(void *data, int64_t miliseconds);
    int (*media_get_state)(void *data);
    uint32_t version;
    const char *unversioned_id;
    obs_missing_files_t *(*missing_files)(void *data);
    enum gs_color_space (*video_get_color_space)(void *data, size_t count, const enum gs_color_space *preferred_spaces);
    void (*filter_add)(void *data, obs_source_t *source);
    const char *(*get_dark_icon)(void *type_data);
    const char *(*get_light_icon)(void *type_data);
};

struct ObsApi {
    void (*blog)(int log_level, const char *format, ...);
    uint64_t (*os_gettime_ns)(void);
    void (*obs_register_source_s)(const struct obs_source_info *info, size_t size);
    void (*obs_source_output_audio)(obs_source_t *source, const struct obs_source_audio *audio);
    void (*obs_enter_graphics)(void);
    void (*obs_leave_graphics)(void);
    int (*gs_get_device_type)(void);
    void *(*gs_get_device_obj)(void);

    gs_texture_t *(*gs_texture_create)(uint32_t width, uint32_t height, enum gs_color_format color_format, uint32_t levels, const uint8_t **data, uint32_t flags);
    gs_texture_t *(*gs_texture_open_shared)(uint32_t handle);
    void (*gs_texture_destroy)(gs_texture_t *tex);
    gs_eparam_t *(*gs_effect_get_param_by_name)(const gs_effect_t *effect, const char *name);
    void (*gs_effect_set_texture)(gs_eparam_t *param, gs_texture_t *val);
    void (*gs_effect_set_texture_srgb)(gs_eparam_t *param, gs_texture_t *val);
    void (*gs_draw_sprite)(gs_texture_t *tex, uint32_t flip, uint32_t width, uint32_t height);

    void (*obs_data_set_default_string)(obs_data_t *data, const char *name, const char *val);
    void (*obs_data_set_default_int)(obs_data_t *data, const char *name, long long val);
    void (*obs_data_set_default_bool)(obs_data_t *data, const char *name, bool val);
    const char *(*obs_data_get_string)(obs_data_t *data, const char *name);
    long long (*obs_data_get_int)(obs_data_t *data, const char *name);
    bool (*obs_data_get_bool)(obs_data_t *data, const char *name);

    obs_properties_t *(*obs_properties_create)(void);
    obs_property_t *(*obs_properties_add_list)(obs_properties_t *props, const char *name, const char *description, enum obs_combo_type type, enum obs_combo_format format);
    size_t (*obs_property_list_add_string)(obs_property_t *p, const char *name, const char *val);
    obs_property_t *(*obs_properties_add_text)(obs_properties_t *props, const char *name, const char *description, enum obs_text_type type);
    obs_property_t *(*obs_properties_add_int)(obs_properties_t *props, const char *name, const char *description, int min, int max, int step);
    obs_property_t *(*obs_properties_add_bool)(obs_properties_t *props, const char *name, const char *description);
    obs_property_t *(*obs_properties_add_button)(obs_properties_t *props, const char *name, const char *text, obs_property_clicked_t callback);
    obs_property_t *(*obs_properties_add_button2)(obs_properties_t *props, const char *name, const char *text, obs_property_clicked_t callback, void *priv);
    obs_property_t *(*obs_properties_get)(obs_properties_t *props, const char *property);
    void (*obs_property_set_description)(obs_property_t *p, const char *description);
    void (*obs_property_set_visible)(obs_property_t *p, bool visible);
    void (*obs_property_set_enabled)(obs_property_t *p, bool enabled);
    void (*obs_property_set_modified_callback)(obs_property_t *p, obs_property_modified_t modified);
    void (*obs_property_list_clear)(obs_property_t *p);
    void (*obs_source_update_properties)(obs_source_t *source);

    bool load() {
        HMODULE mod = GetModuleHandleA("obs.dll");
        if (!mod) return false;
        auto sym = [mod]<typename T>(T &fn, const char *name) -> bool {
            fn = reinterpret_cast<T>(GetProcAddress(mod, name));
            return fn != nullptr;
        };
        bool ok = true;
        ok &= sym(blog, "blog");
        ok &= sym(os_gettime_ns, "os_gettime_ns");
        ok &= sym(obs_register_source_s, "obs_register_source_s");
        ok &= sym(obs_source_output_audio, "obs_source_output_audio");
        ok &= sym(obs_enter_graphics, "obs_enter_graphics");
        ok &= sym(obs_leave_graphics, "obs_leave_graphics");
        sym(gs_get_device_type, "gs_get_device_type");
        sym(gs_get_device_obj, "gs_get_device_obj");
        sym(gs_texture_create, "gs_texture_create");
        ok &= sym(gs_texture_open_shared, "gs_texture_open_shared");
        ok &= sym(gs_texture_destroy, "gs_texture_destroy");
        ok &= sym(gs_effect_get_param_by_name, "gs_effect_get_param_by_name");
        ok &= sym(gs_effect_set_texture, "gs_effect_set_texture");
        sym(gs_effect_set_texture_srgb, "gs_effect_set_texture_srgb");
        ok &= sym(gs_draw_sprite, "gs_draw_sprite");
        ok &= sym(obs_data_set_default_string, "obs_data_set_default_string");
        ok &= sym(obs_data_set_default_int, "obs_data_set_default_int");
        ok &= sym(obs_data_set_default_bool, "obs_data_set_default_bool");
        ok &= sym(obs_data_get_string, "obs_data_get_string");
        ok &= sym(obs_data_get_int, "obs_data_get_int");
        ok &= sym(obs_data_get_bool, "obs_data_get_bool");
        ok &= sym(obs_properties_create, "obs_properties_create");
        ok &= sym(obs_properties_add_list, "obs_properties_add_list");
        ok &= sym(obs_property_list_add_string, "obs_property_list_add_string");
        ok &= sym(obs_properties_add_text, "obs_properties_add_text");
        ok &= sym(obs_properties_add_int, "obs_properties_add_int");
        ok &= sym(obs_properties_add_bool, "obs_properties_add_bool");
        ok &= sym(obs_properties_add_button, "obs_properties_add_button");
        sym(obs_properties_add_button2, "obs_properties_add_button2");
        ok &= sym(obs_properties_get, "obs_properties_get");
        sym(obs_property_set_description, "obs_property_set_description");
        ok &= sym(obs_property_set_visible, "obs_property_set_visible");
        ok &= sym(obs_property_set_enabled, "obs_property_set_enabled");
        ok &= sym(obs_property_set_modified_callback, "obs_property_set_modified_callback");
        ok &= sym(obs_property_list_clear, "obs_property_list_clear");
        sym(obs_source_update_properties, "obs_source_update_properties");
        return ok;
    }
};

extern ObsApi g_obs;
