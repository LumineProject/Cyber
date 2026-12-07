# Lumine NativeAOT embedding helper.
# Usage:
#   include(path/to/LumineEmbed.cmake)
#   lumine_embed_target(MyGame "path/to/lumine_embed.dll" "path/to/lumine_embed.lib")
# On ELF/macOS, pass the shared/static library as LIBRARY and omit IMPORT_LIBRARY.

function(lumine_embed_target TARGET LIBRARY)
	if(NOT TARGET "${TARGET}")
		message(FATAL_ERROR "lumine_embed_target: target '${TARGET}' does not exist")
	endif()

	get_filename_component(_lumine_sdk_root "${CMAKE_CURRENT_LIST_DIR}/../.." ABSOLUTE)
	target_include_directories("${TARGET}" PRIVATE "${_lumine_sdk_root}/include")

	if(WIN32 AND ARGC GREATER 2 AND NOT "${ARGV2}" STREQUAL "")
		target_link_libraries("${TARGET}" PRIVATE "${ARGV2}")
	else()
		target_link_libraries("${TARGET}" PRIVATE "${LIBRARY}")
	endif()

	if(WIN32)
		add_custom_command(TARGET "${TARGET}" POST_BUILD
			COMMAND ${CMAKE_COMMAND} -E copy_if_different
					"${LIBRARY}" "$<TARGET_FILE_DIR:${TARGET}>"
			VERBATIM)
	endif()
endfunction()
