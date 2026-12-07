#pragma once

/*
 * C++ convenience layer for Lumine embedding ABI v1.
 * The C ABI remains authoritative; this header only adds value-style option builders.
 */
#include "lumine_embed.h"
#include <cstdint>

#ifndef LUMINE_NO_CPP_WRAPPER
namespace lumine {

inline lumine_vm_options_t trusted_options() noexcept {
	return lumine_vm_options_t LUMINE_VM_OPTIONS_INIT;
}

inline lumine_vm_options_t game_script_options() noexcept {
	return lumine_vm_options_t LUMINE_VM_OPTIONS_GAME_SCRIPT_INIT;
}

inline lumine_vm_options_t deterministic_game_script_options() noexcept {
	return lumine_vm_options_t LUMINE_VM_OPTIONS_DETERMINISTIC_GAME_SCRIPT_INIT;
}

inline lumine_execution_limits_t execution_limits(
	std::uint64_t max_instructions = 0,
	std::uint64_t max_host_calls = 0,
	std::uint64_t max_allocations = 0,
	std::uint64_t max_wall_time_us = 0) noexcept {
	lumine_execution_limits_t limits = LUMINE_EXECUTION_LIMITS_INIT;
	limits.max_instructions = max_instructions;
	limits.max_host_calls = max_host_calls;
	limits.max_allocations = max_allocations;
	limits.max_wall_time_us = max_wall_time_us;
	return limits;
}

} // namespace lumine
#endif
