#ifndef LUMINE_EMBED_H
#define LUMINE_EMBED_H

/*
 * Lumine Embedding ABI v1
 * -----------------------
 * Stable C ABI for embedding the Lumine VM/JIT in C and C++ engines.
 * The NativeAOT shared/static library does not require an installed .NET runtime.
 * All strings are UTF-8. VM pointers are 64-bit virtual Lumine addresses, never raw host pointers.
 */

#include <stddef.h>
#include <stdint.h>

#define LUMINE_EMBED_ABI_VERSION 1u
#define LUMINE_EMBED_ABI_MIN_VERSION 2u

#if defined(_WIN32)
#  define LUMINE_CALL __cdecl
#  if defined(LUMINE_STATIC)
#    define LUMINE_API
#  elif defined(LUMINE_BUILD)
#    define LUMINE_API __declspec(dllexport)
#  else
#    define LUMINE_API __declspec(dllimport)
#  endif
#else
#  define LUMINE_CALL
#  if defined(__GNUC__) || defined(__clang__)
#    define LUMINE_API __attribute__((visibility("default")))
#  else
#    define LUMINE_API
#  endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef void* lumine_vm_t;
typedef uint64_t lumine_ptr_t;

typedef enum lumine_error_t {
	LUMINE_OK                 = 0,
	LUMINE_ERROR              = -1,
	LUMINE_E_INVALID_ARGUMENT = -2,
	LUMINE_E_LOAD             = -3,
	LUMINE_E_TRAP             = -4,
	LUMINE_E_JIT              = -5,
	LUMINE_E_NOT_FOUND        = -6,
	LUMINE_E_UNSUPPORTED      = -7,
	LUMINE_E_ACCESS_DENIED    = -8,
	LUMINE_E_INTERRUPTED      = -9,
	LUMINE_E_BUDGET_EXCEEDED = -10,
	LUMINE_E_INTERNAL         = -127
} lumine_error_t;

typedef enum lumine_type_t {
	LUMINE_VOID = 0,
	LUMINE_BOOL = 1,
	LUMINE_I8 = 2,
	LUMINE_I16 = 3,
	LUMINE_I32 = 4,
	LUMINE_I64 = 5,
	LUMINE_U8 = 6,
	LUMINE_U16 = 7,
	LUMINE_U32 = 8,
	LUMINE_U64 = 9,
	LUMINE_F32 = 10,
	LUMINE_F64 = 11,
	LUMINE_ISIZE = 12,
	LUMINE_USIZE = 13,
	LUMINE_PTR = 14
} lumine_type_t;

typedef enum lumine_execution_mode_t {
	LUMINE_EXEC_INTERPRETER = 0,
	LUMINE_EXEC_AUTO = 1,
	LUMINE_EXEC_JIT = 2
} lumine_execution_mode_t;

typedef enum lumine_vm_flags_t {
	LUMINE_VM_NONE = 0,
	/* Compile every currently loaded function during VM creation instead of lazily. */
	LUMINE_VM_EAGER_JIT = 1u << 0
} lumine_vm_flags_t;

typedef enum lumine_feature_t {
	LUMINE_FEATURE_NATIVE_AOT         = UINT64_C(1) << 0,
	LUMINE_FEATURE_PERSISTENT_VM      = UINT64_C(1) << 1,
	LUMINE_FEATURE_VIRTUAL_MEMORY     = UINT64_C(1) << 2,
	LUMINE_FEATURE_HOST_CALLBACKS     = UINT64_C(1) << 3,
	LUMINE_FEATURE_HOT_RELOAD         = UINT64_C(1) << 4,
	LUMINE_FEATURE_NATIVE_JIT_X64     = UINT64_C(1) << 5,
	LUMINE_FEATURE_WX_EXECUTABLE_MEM  = UINT64_C(1) << 6,
	LUMINE_FEATURE_CAPABILITY_SANDBOX = UINT64_C(1) << 7,
	LUMINE_FEATURE_FUNCTION_HINTS     = UINT64_C(1) << 8,
	LUMINE_FEATURE_EXECUTION_BUDGETS  = UINT64_C(1) << 9,
	LUMINE_FEATURE_EXTERNAL_INTERRUPT = UINT64_C(1) << 10
} lumine_feature_t;

/* Runtime access policy. These are VM capabilities, not operating-system security tokens. */
typedef enum lumine_capability_t {
	LUMINE_CAP_NONE                   = UINT64_C(0),
	LUMINE_CAP_RUNTIME_JIT            = UINT64_C(1) << 0,
	LUMINE_CAP_HOST_CALLS             = UINT64_C(1) << 1,
	LUMINE_CAP_CONSOLE                = UINT64_C(1) << 2,
	LUMINE_CAP_ASYNC_RUNTIME          = UINT64_C(1) << 3,
	LUMINE_CAP_THREADS                = UINT64_C(1) << 4,
	LUMINE_CAP_REFLECTION             = UINT64_C(1) << 5,
	LUMINE_CAP_ASSEMBLY_FILE_LOADING  = UINT64_C(1) << 6,
	LUMINE_CAP_FILE_SYSTEM            = UINT64_C(1) << 7,
	LUMINE_CAP_NETWORK                = UINT64_C(1) << 8,
	LUMINE_CAP_PROCESS                = UINT64_C(1) << 9,
	LUMINE_CAP_ENVIRONMENT            = UINT64_C(1) << 10,
	LUMINE_CAP_OS_TIME                = UINT64_C(1) << 11,
	LUMINE_CAP_NATIVE_LIBRARY_LOADING = UINT64_C(1) << 12,
	LUMINE_CAP_NATIVE_INTEROP         = UINT64_C(1) << 13,
	LUMINE_CAP_ALL                    = UINT64_MAX
} lumine_capability_t;

/* A practical engine-script profile: no console/files/network/process/env/native libraries/OS threads. */
#define LUMINE_CAP_GAME_SCRIPT_DEFAULT \
    (LUMINE_CAP_RUNTIME_JIT | LUMINE_CAP_HOST_CALLS | LUMINE_CAP_ASYNC_RUNTIME | LUMINE_CAP_REFLECTION)

#define LUMINE_CAP_DETERMINISTIC_GAME_SCRIPT_DEFAULT \
    (LUMINE_CAP_RUNTIME_JIT | LUMINE_CAP_HOST_CALLS | LUMINE_CAP_REFLECTION)

typedef enum lumine_policy_flags_t {
	LUMINE_POLICY_NONE                       = 0,
	LUMINE_POLICY_ENFORCE_HOST_ALLOWLIST     = 1u << 0,
	LUMINE_POLICY_ENFORCE_ASSEMBLY_ALLOWLIST = 1u << 1
} lumine_policy_flags_t;

typedef enum lumine_function_execution_hint_t {
	LUMINE_FUNCTION_DEFAULT = 0,
	LUMINE_FUNCTION_PREFER_JIT = 1,
	LUMINE_FUNCTION_NO_RUNTIME_JIT = 2
} lumine_function_execution_hint_t;

typedef enum lumine_execution_abort_reason_t {
	LUMINE_ABORT_NONE = 0,
	LUMINE_ABORT_INTERRUPTED = 1,
	LUMINE_ABORT_INSTRUCTION_LIMIT = 2,
	LUMINE_ABORT_HOST_CALL_LIMIT = 3,
	LUMINE_ABORT_ALLOCATION_LIMIT = 4,
	LUMINE_ABORT_WALL_TIME_LIMIT = 5
} lumine_execution_abort_reason_t;

/* ABI-fixed 16-byte value. Keep this layout identical across C/C++ and NativeAOT. */
typedef struct lumine_value_t {
	uint8_t type;
	uint8_t _padding[7];
	uint64_t bits;
} lumine_value_t;

typedef struct lumine_version_t {
	uint16_t major;
	uint16_t minor;
	uint16_t patch;
	uint16_t reserved;
} lumine_version_t;

/*
 * Initialize with LUMINE_VM_OPTIONS_INIT before overriding fields.
 * struct_size provides forward-compatible tail extension.
 */
typedef struct lumine_vm_options_t {
	uint32_t struct_size;
	uint32_t abi_version;
	uint32_t execution_mode; /* lumine_execution_mode_t */
	uint32_t flags;          /* lumine_vm_flags_t */
	int32_t max_call_depth;  /* <=0 => runtime default (4096) */
	uint32_t reserved0;
	const char* base_directory_utf8; /* optional probing/base directory */

	/* Capability and policy fields. Short option structs use trusted defaults. */
	uint64_t capabilities; /* lumine_capability_t bit mask */
	const char* const* allowed_host_imports_utf8;
	size_t allowed_host_import_count;
	const char* const* allowed_assemblies_utf8;
	size_t allowed_assembly_count;
	uint32_t policy_flags; /* lumine_policy_flags_t */
	uint32_t reserved1;
	/* 0 => runtime default. Caps VM-addressable memory, not host/JIT metadata. */
	uint64_t max_memory_bytes;

	/* Execution limits. All execution limits are per top-level run/invoke; 0 means unlimited. */
	uint64_t max_instructions;
	uint64_t max_host_calls;
	uint64_t max_allocations;
	uint64_t max_wall_time_us;
} lumine_vm_options_t;

#define LUMINE_VM_OPTIONS_INIT \
    { (uint32_t)sizeof(lumine_vm_options_t), LUMINE_EMBED_ABI_VERSION, \
      (uint32_t)LUMINE_EXEC_AUTO, (uint32_t)LUMINE_VM_NONE, 4096, 0u, NULL, \
      (uint64_t)LUMINE_CAP_ALL, NULL, 0u, NULL, 0u, (uint32_t)LUMINE_POLICY_NONE, 0u, UINT64_C(0), \
      UINT64_C(0), UINT64_C(0), UINT64_C(0), UINT64_C(0) }

#define LUMINE_VM_OPTIONS_GAME_SCRIPT_INIT \
    { (uint32_t)sizeof(lumine_vm_options_t), LUMINE_EMBED_ABI_VERSION, \
      (uint32_t)LUMINE_EXEC_AUTO, (uint32_t)LUMINE_VM_NONE, 4096, 0u, NULL, \
      (uint64_t)LUMINE_CAP_GAME_SCRIPT_DEFAULT, NULL, 0u, NULL, 0u, \
      (uint32_t)LUMINE_POLICY_ENFORCE_HOST_ALLOWLIST, 0u, UINT64_C(67108864), \
      UINT64_C(10000000), UINT64_C(65536), UINT64_C(65536), UINT64_C(250000) }

#define LUMINE_VM_OPTIONS_DETERMINISTIC_GAME_SCRIPT_INIT \
    { (uint32_t)sizeof(lumine_vm_options_t), LUMINE_EMBED_ABI_VERSION, \
      (uint32_t)LUMINE_EXEC_AUTO, (uint32_t)LUMINE_VM_NONE, 4096, 0u, NULL, \
      (uint64_t)LUMINE_CAP_DETERMINISTIC_GAME_SCRIPT_DEFAULT, NULL, 0u, NULL, 0u, \
      (uint32_t)LUMINE_POLICY_ENFORCE_HOST_ALLOWLIST, 0u, UINT64_C(67108864), \
      UINT64_C(10000000), UINT64_C(65536), UINT64_C(65536), UINT64_C(250000) }

typedef struct lumine_jit_stats_t {
	uint32_t struct_size;
	uint32_t functions_compiled;
	uint64_t code_bytes;
	uint64_t invocations;
	uint64_t slow_path_calls;
} lumine_jit_stats_t;

#define LUMINE_JIT_STATS_INIT \
    { (uint32_t)sizeof(lumine_jit_stats_t), 0u, UINT64_C(0), UINT64_C(0), UINT64_C(0) }

typedef struct lumine_execution_limits_t {
	uint32_t struct_size;
	uint32_t reserved;
	uint64_t max_instructions;
	uint64_t max_host_calls;
	uint64_t max_allocations;
	uint64_t max_wall_time_us;
} lumine_execution_limits_t;

#define LUMINE_EXECUTION_LIMITS_INIT \
    { (uint32_t)sizeof(lumine_execution_limits_t), 0u, UINT64_C(0), UINT64_C(0), UINT64_C(0), UINT64_C(0) }

typedef struct lumine_execution_stats_t {
	uint32_t struct_size;
	uint32_t abort_reason; /* lumine_execution_abort_reason_t */
	uint64_t instructions;
	uint64_t host_calls;
	uint64_t allocations;
	uint64_t elapsed_us;
} lumine_execution_stats_t;

#define LUMINE_EXECUTION_STATS_INIT \
    { (uint32_t)sizeof(lumine_execution_stats_t), (uint32_t)LUMINE_ABORT_NONE, \
      UINT64_C(0), UINT64_C(0), UINT64_C(0), UINT64_C(0) }

/* A host callback returns LUMINE_OK or any non-zero application status. */
typedef int (LUMINE_CALL *lumine_host_callback_t)(
	void* user_data,
	const lumine_value_t* args,
	int arg_count,
	lumine_value_t* result);

/* ---------- Runtime / feature discovery ---------- */
LUMINE_API uint32_t LUMINE_CALL lumine_embed_abi_version(void);
LUMINE_API uint64_t LUMINE_CALL lumine_runtime_features(void);
/* Returns required UTF-8 byte count excluding NUL. buffer may be NULL. */
LUMINE_API size_t LUMINE_CALL lumine_runtime_version(char* buffer, size_t capacity);
LUMINE_API int LUMINE_CALL lumine_type_sizeof(uint8_t type);

/* ---------- VM lifetime ---------- */
/* Legacy convenience constructor; defaults to AUTO (native JIT when supported). */
LUMINE_API lumine_vm_t LUMINE_CALL lumine_vm_create(const char* assembly_path_utf8);
LUMINE_API lumine_vm_t LUMINE_CALL lumine_vm_create_ex(
	const char* assembly_path_utf8,
	const lumine_vm_options_t* options);
LUMINE_API lumine_vm_t LUMINE_CALL lumine_vm_create_from_memory(
	const uint8_t* image,
	size_t image_size,
	const lumine_vm_options_t* options);
LUMINE_API void LUMINE_CALL lumine_vm_destroy(lumine_vm_t vm);

/* ---------- Assembly metadata ---------- */
LUMINE_API size_t LUMINE_CALL lumine_vm_assembly_name(lumine_vm_t vm, char* buffer, size_t capacity);
LUMINE_API int LUMINE_CALL lumine_vm_assembly_version(lumine_vm_t vm, lumine_version_t* version);
/* Capability union declared by the loaded bytecode image. */
LUMINE_API uint64_t LUMINE_CALL lumine_vm_required_capabilities(lumine_vm_t vm);
/* Security/audit reflection over external host imports and Lumine assembly references. */
LUMINE_API int LUMINE_CALL lumine_vm_host_import_count(lumine_vm_t vm);
LUMINE_API size_t LUMINE_CALL lumine_vm_host_import_name(lumine_vm_t vm, int import_index, char* buffer,
	size_t capacity);
LUMINE_API uint64_t LUMINE_CALL lumine_vm_host_import_required_capability(lumine_vm_t vm, int import_index);
LUMINE_API int LUMINE_CALL lumine_vm_reference_count(lumine_vm_t vm);
LUMINE_API size_t LUMINE_CALL lumine_vm_reference_name(lumine_vm_t vm, int reference_index, char* buffer,
	size_t capacity);

/* ---------- Execution ---------- */
LUMINE_API int LUMINE_CALL lumine_vm_run(
	lumine_vm_t vm,
	const lumine_value_t* args,
	int arg_count,
	lumine_value_t* result);
LUMINE_API int LUMINE_CALL lumine_vm_invoke(
	lumine_vm_t vm,
	const char* export_name_utf8,
	const lumine_value_t* args,
	int arg_count,
	lumine_value_t* result);
LUMINE_API int LUMINE_CALL lumine_vm_invoke_export_index(
	lumine_vm_t vm,
	int export_index,
	const lumine_value_t* args,
	int arg_count,
	lumine_value_t* result);
LUMINE_API int LUMINE_CALL lumine_vm_has_export(lumine_vm_t vm, const char* export_name_utf8);

/* ---------- Export reflection ---------- */
LUMINE_API int LUMINE_CALL lumine_vm_export_count(lumine_vm_t vm);
/* Returns required bytes excluding NUL, or SIZE_MAX on error. */
LUMINE_API size_t LUMINE_CALL lumine_vm_export_name(
	lumine_vm_t vm, int export_index, char* buffer, size_t capacity);
/* Returns parameter count, or SIZE_MAX on error. parameter_types may be NULL. */
LUMINE_API size_t LUMINE_CALL lumine_vm_export_signature(
	lumine_vm_t vm,
	int export_index,
	uint8_t* return_type,
	uint8_t* parameter_types,
	size_t parameter_capacity);
/* Resolves an overload by exact parameter types and returns the public export index. */
LUMINE_API int LUMINE_CALL lumine_vm_resolve_export(
	lumine_vm_t vm,
	const char* name_utf8,
	const uint8_t* parameter_types,
	int parameter_count);
LUMINE_API int LUMINE_CALL lumine_vm_export_function_index(lumine_vm_t vm, int export_index);

/* ---------- Interpreter/JIT policy ---------- */
/* Effective mode. JIT/AUTO always fall back to the interpreter if JIT is unavailable/forbidden. */
LUMINE_API int LUMINE_CALL lumine_vm_execution_mode(lumine_vm_t vm);
/* Original requested mode from options. */
LUMINE_API int LUMINE_CALL lumine_vm_requested_execution_mode(lumine_vm_t vm);
/* Capability changes take effect on subsequent dispatch/host calls. Revoking JIT never stops bytecode execution. */
LUMINE_API uint64_t LUMINE_CALL lumine_vm_capabilities(lumine_vm_t vm);
LUMINE_API int LUMINE_CALL lumine_vm_set_capabilities(lumine_vm_t vm, uint64_t capabilities);
LUMINE_API int LUMINE_CALL lumine_vm_allow_host_import(lumine_vm_t vm, const char* name_utf8);
LUMINE_API int LUMINE_CALL lumine_vm_deny_host_import(lumine_vm_t vm, const char* name_utf8);
LUMINE_API int LUMINE_CALL lumine_vm_set_host_allowlist_enforced(lumine_vm_t vm, int enabled);
LUMINE_API int LUMINE_CALL lumine_vm_allow_assembly(lumine_vm_t vm, const char* name_utf8);
LUMINE_API int LUMINE_CALL lumine_vm_set_assembly_allowlist_enforced(lumine_vm_t vm, int enabled);
/* Raw function index -> lumine_function_execution_hint_t, or negative lumine_error_t. */
LUMINE_API int LUMINE_CALL lumine_vm_function_execution_hint(lumine_vm_t vm, int function_index);

LUMINE_API int LUMINE_CALL lumine_vm_set_max_call_depth(lumine_vm_t vm, int depth);
LUMINE_API int LUMINE_CALL lumine_vm_get_max_call_depth(lumine_vm_t vm);
/* Per-top-level-call execution budgets. 0 in a field means unlimited. */
LUMINE_API int LUMINE_CALL lumine_vm_set_execution_limits(lumine_vm_t vm, const lumine_execution_limits_t* limits);
LUMINE_API int LUMINE_CALL lumine_vm_get_execution_limits(lumine_vm_t vm, lumine_execution_limits_t* limits);
LUMINE_API int LUMINE_CALL lumine_vm_execution_stats(lumine_vm_t vm, lumine_execution_stats_t* stats);
/* Thread-safe cooperative interruption. request_interrupt intentionally does not wait for VM execution locks. */
LUMINE_API int LUMINE_CALL lumine_vm_request_interrupt(lumine_vm_t vm);
LUMINE_API int LUMINE_CALL lumine_vm_clear_interrupt(lumine_vm_t vm);
/* Returns 1/0 or a negative lumine_error_t. */
LUMINE_API int LUMINE_CALL lumine_vm_interrupt_requested(lumine_vm_t vm);
LUMINE_API int LUMINE_CALL lumine_vm_jit_compile_all(lumine_vm_t vm);
/* function_index is the raw Lumine assembly function index; use lumine_vm_export_function_index for exports. */
LUMINE_API int LUMINE_CALL lumine_vm_jit_is_compiled(lumine_vm_t vm, int function_index);
LUMINE_API int LUMINE_CALL lumine_vm_jit_stats(lumine_vm_t vm, lumine_jit_stats_t* stats);

/* ---------- Checked VM virtual memory ---------- */
LUMINE_API uint64_t LUMINE_CALL lumine_vm_memory_limit(lumine_vm_t vm);
LUMINE_API uint64_t LUMINE_CALL lumine_vm_memory_high_water(lumine_vm_t vm);
LUMINE_API lumine_ptr_t LUMINE_CALL lumine_vm_memory_alloc(lumine_vm_t vm, uint64_t size);
LUMINE_API int LUMINE_CALL lumine_vm_memory_free(lumine_vm_t vm, lumine_ptr_t pointer);
LUMINE_API int LUMINE_CALL lumine_vm_memory_read(
	lumine_vm_t vm, lumine_ptr_t pointer, uint8_t* destination, size_t length);
LUMINE_API int LUMINE_CALL lumine_vm_memory_write(
	lumine_vm_t vm, lumine_ptr_t pointer, const uint8_t* source, size_t length);
LUMINE_API int LUMINE_CALL lumine_vm_memory_load(
	lumine_vm_t vm, lumine_ptr_t pointer, uint8_t type, lumine_value_t* result);
LUMINE_API int LUMINE_CALL lumine_vm_memory_store(
	lumine_vm_t vm, lumine_ptr_t pointer, lumine_value_t value);

/* ---------- Host API bridge ---------- */
LUMINE_API int LUMINE_CALL lumine_vm_register_host(
	lumine_vm_t vm,
	const char* name_utf8,
	lumine_host_callback_t callback,
	void* user_data);
/* Returns 1 when removed, 0 when absent, or a negative lumine_error_t on failure. */
LUMINE_API int LUMINE_CALL lumine_vm_unregister_host(lumine_vm_t vm, const char* name_utf8);
/* Returns 1/0 or a negative lumine_error_t on failure. */
LUMINE_API int LUMINE_CALL lumine_vm_has_host(lumine_vm_t vm, const char* name_utf8);

/* ---------- Hot reload ---------- */
LUMINE_API int LUMINE_CALL lumine_vm_reload(lumine_vm_t vm);
LUMINE_API int LUMINE_CALL lumine_vm_reload_from_memory(
	lumine_vm_t vm,
	const uint8_t* image,
	size_t image_size,
	const char* base_directory_utf8);

/* ---------- Diagnostics ---------- */
/* Returns required UTF-8 bytes excluding NUL. buffer may be NULL. vm=NULL queries create/global errors. */
LUMINE_API size_t LUMINE_CALL lumine_vm_last_error(lumine_vm_t vm, char* buffer, size_t capacity);
LUMINE_API int LUMINE_CALL lumine_vm_last_error_code(lumine_vm_t vm);

/* ---------- C value helpers (header-only) ---------- */
static inline lumine_value_t lumine_value_raw(lumine_type_t type, uint64_t bits) {
	lumine_value_t value = { (uint8_t)type, {0,0,0,0,0,0,0}, bits };
	return value;
}
static inline lumine_value_t lumine_value_bool(int value) {
	return lumine_value_raw(LUMINE_BOOL, value ? 1u : 0u);
}
static inline lumine_value_t lumine_value_i8(int8_t value) {
	return lumine_value_raw(LUMINE_I8, (uint64_t)(int64_t)value);
}
static inline lumine_value_t lumine_value_i16(int16_t value) {
	return lumine_value_raw(LUMINE_I16, (uint64_t)(int64_t)value);
}
static inline lumine_value_t lumine_value_i32(int32_t value) {
	return lumine_value_raw(LUMINE_I32, (uint64_t)(int64_t)value);
}
static inline lumine_value_t lumine_value_i64(int64_t value) {
	return lumine_value_raw(LUMINE_I64, (uint64_t)value);
}
static inline lumine_value_t lumine_value_u8(uint8_t value) {
	return lumine_value_raw(LUMINE_U8, value);
}
static inline lumine_value_t lumine_value_u16(uint16_t value) {
	return lumine_value_raw(LUMINE_U16, value);
}
static inline lumine_value_t lumine_value_u32(uint32_t value) {
	return lumine_value_raw(LUMINE_U32, value);
}
static inline lumine_value_t lumine_value_u64(uint64_t value) {
	return lumine_value_raw(LUMINE_U64, value);
}
static inline lumine_value_t lumine_value_isize(int64_t value) {
	return lumine_value_raw(LUMINE_ISIZE, (uint64_t)value);
}
static inline lumine_value_t lumine_value_usize(uint64_t value) {
	return lumine_value_raw(LUMINE_USIZE, value);
}
static inline lumine_value_t lumine_value_ptr(lumine_ptr_t value) {
	return lumine_value_raw(LUMINE_PTR, value);
}

static inline lumine_value_t lumine_value_f32(float value) {
	union { float f; uint32_t u; } bits;
	bits.f = value;
	return lumine_value_raw(LUMINE_F32, bits.u);
}
static inline lumine_value_t lumine_value_f64(double value) {
	union { double f; uint64_t u; } bits;
	bits.f = value;
	return lumine_value_raw(LUMINE_F64, bits.u);
}
static inline int32_t lumine_as_i32(lumine_value_t value) {
	return (int32_t)value.bits;
}
static inline int64_t lumine_as_i64(lumine_value_t value) {
	return (int64_t)value.bits;
}
static inline uint64_t lumine_as_u64(lumine_value_t value) {
	return value.bits;
}
static inline lumine_ptr_t lumine_as_ptr(lumine_value_t value) {
	return value.bits;
}
static inline float lumine_as_f32(lumine_value_t value) {
	union { uint32_t u; float f; } bits;
	bits.u = (uint32_t)value.bits;
	return bits.f;
}
static inline double lumine_as_f64(lumine_value_t value) {
	union { uint64_t u; double f; } bits;
	bits.u = value.bits;
	return bits.f;
}

#ifdef __cplusplus
} /* extern "C" */

#ifndef LUMINE_NO_CPP_WRAPPER
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

namespace lumine {

inline std::string last_error(lumine_vm_t vm = nullptr) {
	const size_t size = lumine_vm_last_error(vm, nullptr, 0);
	if (size == 0) return {};
	std::string text(size + 1, '\0');
	lumine_vm_last_error(vm, text.data(), text.size());
	text.resize(size);
	return text;
}

class error : public std::runtime_error {
public:
	explicit error(const std::string& text, int code = LUMINE_ERROR)
		: std::runtime_error(text), code_(code) {}
	int code() const noexcept { return code_; }
private:
	int code_;
};

inline void check(int status, lumine_vm_t vm = nullptr) {
	if (status == LUMINE_OK) return;
	throw error(last_error(vm), status);
}

class vm {
public:
	vm() noexcept = default;
	explicit vm(const char* path, const lumine_vm_options_t* options = nullptr)
		: handle_(options ? lumine_vm_create_ex(path, options) : lumine_vm_create(path)) {
		if (!handle_) throw error(last_error(nullptr), lumine_vm_last_error_code(nullptr));
	}

	static vm from_memory(const void* data, size_t size, const lumine_vm_options_t* options = nullptr) {
		vm out;
		out.handle_ = lumine_vm_create_from_memory(static_cast<const uint8_t*>(data), size, options);
		if (!out.handle_) throw error(last_error(nullptr), lumine_vm_last_error_code(nullptr));
		return out;
	}

	~vm() {
		reset();
	}
	vm(const vm&) = delete;
	vm& operator=(const vm&) = delete;
	vm(vm&& other) noexcept : handle_(std::exchange(other.handle_, nullptr)) {}
	vm& operator=(vm&& other) noexcept {
		if (this != &other) {
			reset();
			handle_ = std::exchange(other.handle_, nullptr);
		}
		return *this;
	}

	lumine_vm_t get() const noexcept { return handle_; }
	explicit operator bool() const noexcept { return handle_ != nullptr; }

	void reset() noexcept {
		if (handle_) {
			lumine_vm_destroy(handle_);
			handle_ = nullptr;
		}
	}

	lumine_value_t run(const std::vector<lumine_value_t>& args = {}) const {
		lumine_value_t result{};
		check(lumine_vm_run(handle_, args.data(), static_cast<int>(args.size()), &result), handle_);
		return result;
	}

	lumine_value_t invoke(const char* name, const std::vector<lumine_value_t>& args = {}) const {
		lumine_value_t result{};
		check(lumine_vm_invoke(handle_, name, args.data(), static_cast<int>(args.size()), &result), handle_);
		return result;
	}

	int resolve(const char* name, const std::vector<lumine_type_t>& params = {}) const {
		std::vector<uint8_t> raw;
		raw.reserve(params.size());
		for (auto p : params) raw.push_back(static_cast<uint8_t>(p));
		const int index = lumine_vm_resolve_export(handle_, name, raw.data(), static_cast<int>(raw.size()));
		if (index < 0) throw error(last_error(handle_), lumine_vm_last_error_code(handle_));
		return index;
	}

	lumine_value_t invoke(int export_index, const std::vector<lumine_value_t>& args = {}) const {
		lumine_value_t result{};
		check(lumine_vm_invoke_export_index(handle_, export_index, args.data(), static_cast<int>(args.size()),
			&result), handle_);
		return result;
	}

	void register_host(const char* name, lumine_host_callback_t callback, void* user_data = nullptr) const {
		check(lumine_vm_register_host(handle_, name, callback, user_data), handle_);
	}

	lumine_execution_mode_t execution_mode() const {
		const int value = lumine_vm_execution_mode(handle_);
		if (value < 0) throw error(last_error(handle_), lumine_vm_last_error_code(handle_));
		return static_cast<lumine_execution_mode_t>(value);
	}
	lumine_execution_mode_t requested_execution_mode() const {
		const int value = lumine_vm_requested_execution_mode(handle_);
		if (value < 0) throw error(last_error(handle_), lumine_vm_last_error_code(handle_));
		return static_cast<lumine_execution_mode_t>(value);
	}
	uint64_t capabilities() const { return lumine_vm_capabilities(handle_); }
	uint64_t required_capabilities() const { return lumine_vm_required_capabilities(handle_); }
	void set_capabilities(uint64_t value) const { check(lumine_vm_set_capabilities(handle_, value), handle_); }
	uint64_t memory_limit() const { return lumine_vm_memory_limit(handle_); }
	uint64_t memory_high_water() const { return lumine_vm_memory_high_water(handle_); }
	void allow_host(const char* name) const { check(lumine_vm_allow_host_import(handle_, name), handle_); }
	void deny_host(const char* name) const { check(lumine_vm_deny_host_import(handle_, name), handle_); }
	void enforce_host_allowlist(bool enabled = true) const { check(lumine_vm_set_host_allowlist_enforced(handle_,
		enabled ? 1 : 0), handle_); }
	void allow_assembly(const char* name) const { check(lumine_vm_allow_assembly(handle_, name), handle_); }
	void enforce_assembly_allowlist(bool enabled = true) const { check(lumine_vm_set_assembly_allowlist_enforced(handle_, enabled ? 1 : 0), handle_); }
	lumine_function_execution_hint_t function_hint(int function_index) const {
		const int value = lumine_vm_function_execution_hint(handle_, function_index);
		if (value < 0) throw error(last_error(handle_), lumine_vm_last_error_code(handle_));
		return static_cast<lumine_function_execution_hint_t>(value);
	}

	void set_execution_limits(const lumine_execution_limits_t& limits) const {
		check(lumine_vm_set_execution_limits(handle_, &limits), handle_);
	}
	lumine_execution_limits_t execution_limits() const {
		lumine_execution_limits_t limits = LUMINE_EXECUTION_LIMITS_INIT;
		check(lumine_vm_get_execution_limits(handle_, &limits), handle_);
		return limits;
	}
	lumine_execution_stats_t execution_stats() const {
		lumine_execution_stats_t stats = LUMINE_EXECUTION_STATS_INIT;
		check(lumine_vm_execution_stats(handle_, &stats), handle_);
		return stats;
	}
	void request_interrupt() const { check(lumine_vm_request_interrupt(handle_), handle_); }
	void clear_interrupt() const { check(lumine_vm_clear_interrupt(handle_), handle_); }
	bool interrupt_requested() const {
		const int value = lumine_vm_interrupt_requested(handle_);
		if (value < 0) throw error(last_error(handle_), lumine_vm_last_error_code(handle_));
		return value != 0;
	}

	void compile_all() const { check(lumine_vm_jit_compile_all(handle_), handle_); }
	void reload() const { check(lumine_vm_reload(handle_), handle_); }

	lumine_jit_stats_t jit_stats() const {
		lumine_jit_stats_t stats = LUMINE_JIT_STATS_INIT;
		check(lumine_vm_jit_stats(handle_, &stats), handle_);
		return stats;
	}

private:
	lumine_vm_t handle_ = nullptr;
};

} /* namespace lumine */
#endif /* LUMINE_NO_CPP_WRAPPER */
#endif /* __cplusplus */

#if defined(__cplusplus)
static_assert(sizeof(lumine_value_t) == 16, "lumine_value_t ABI must remain 16 bytes");
static_assert(offsetof(lumine_value_t, bits) == 8, "lumine_value_t.bits ABI offset must remain 8");
#else
_Static_assert(sizeof(lumine_value_t) == 16, "lumine_value_t ABI must remain 16 bytes");
_Static_assert(offsetof(lumine_value_t, bits) == 8, "lumine_value_t.bits ABI offset must remain 8");
#endif

#endif /* LUMINE_EMBED_H */
