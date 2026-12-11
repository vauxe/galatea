cmake_minimum_required(VERSION 3.20)
project(GalateaAvatarGPU LANGUAGES C)
set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(WGPU_ROOT "" CACHE PATH "Pinned wgpu-native distribution")
find_path(WGPU_INCLUDE webgpu/wgpu.h PATHS "${WGPU_ROOT}/include" NO_DEFAULT_PATH REQUIRED)
find_library(WGPU_LIBRARY NAMES wgpu_native PATHS "${WGPU_ROOT}/lib" NO_DEFAULT_PATH REQUIRED)

add_executable(studio-assets ../../../../tools/Avatar/studio-assets.c)
target_link_libraries(studio-assets PRIVATE m)
add_custom_command(OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/studio.bin"
  COMMAND studio-assets "${CMAKE_CURRENT_BINARY_DIR}/studio.bin"
  DEPENDS studio-assets
  VERBATIM)
add_custom_target(avatar-studio ALL DEPENDS "${CMAKE_CURRENT_BINARY_DIR}/studio.bin")

add_library(galatea-avatar-gpu-obj OBJECT wgpu-renderer.c)
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  enable_language(CXX)
  set_target_properties(galatea-avatar-gpu-obj PROPERTIES CXX_STANDARD 17 CXX_STANDARD_REQUIRED YES)
  target_sources(galatea-avatar-gpu-obj PRIVATE wsl-gpu.cpp)
  target_include_directories(galatea-avatar-gpu-obj SYSTEM PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/vendor/directx-headers/include"
    "${CMAKE_CURRENT_SOURCE_DIR}/vendor/directx-headers/include/wsl/stubs")
endif()
target_include_directories(galatea-avatar-gpu-obj PRIVATE "${WGPU_INCLUDE}")
find_package(Threads REQUIRED)
target_link_libraries(galatea-avatar-gpu-obj PRIVATE Threads::Threads)
target_compile_options(galatea-avatar-gpu-obj PRIVATE -Wall -Wextra -Werror -fvisibility=hidden -ffunction-sections -fdata-sections)
set_target_properties(galatea-avatar-gpu-obj PROPERTIES POSITION_INDEPENDENT_CODE ON)
add_library(galatea-avatar-gpu SHARED $<TARGET_OBJECTS:galatea-avatar-gpu-obj>)
add_library(galatea-avatar-gpu-static STATIC $<TARGET_OBJECTS:galatea-avatar-gpu-obj>)
set_target_properties(galatea-avatar-gpu-static PROPERTIES OUTPUT_NAME galatea-avatar-gpu)
target_link_libraries(galatea-avatar-gpu PRIVATE "${WGPU_LIBRARY}" m Threads::Threads ${CMAKE_DL_LIBS})
if(APPLE)
  set_target_properties(galatea-avatar-gpu PROPERTIES BUILD_WITH_INSTALL_RPATH TRUE INSTALL_RPATH "@loader_path")
else()
  set_target_properties(galatea-avatar-gpu PROPERTIES BUILD_WITH_INSTALL_RPATH TRUE INSTALL_RPATH "$ORIGIN")
endif()

# Explicit hardware checks; ordinary builds and CI do not execute GPU workloads.
option(GALATEA_AVATAR_CHECKS "Build optional GPU hardware checks" OFF)
if(GALATEA_AVATAR_CHECKS)
  add_executable(check-studio ../../../../tests/Avatar/check-studio.c)
  target_compile_options(check-studio PRIVATE -Wall -Wextra -Werror)
  target_link_libraries(check-studio PRIVATE m)

  find_package(Threads REQUIRED)
  add_executable(check-lifetime ../../../../tests/Avatar/check-lifetime.c)
  target_link_libraries(check-lifetime PRIVATE galatea-avatar-gpu "${WGPU_LIBRARY}" Threads::Threads)
  add_custom_command(TARGET check-lifetime POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_LIBRARY}" "$<TARGET_FILE_DIR:check-lifetime>")

  add_executable(check-glyphs ../../../../tests/Avatar/check-glyphs.c)
  target_include_directories(check-glyphs PRIVATE "${WGPU_INCLUDE}")
  target_link_libraries(check-glyphs PRIVATE "${WGPU_LIBRARY}" m)
  target_compile_options(check-glyphs PRIVATE -Wall -Wextra -Werror)
  if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    target_sources(check-glyphs PRIVATE wsl-gpu.cpp)
    target_include_directories(check-glyphs SYSTEM PRIVATE
      "${CMAKE_CURRENT_SOURCE_DIR}/vendor/directx-headers/include"
      "${CMAKE_CURRENT_SOURCE_DIR}/vendor/directx-headers/include/wsl/stubs")
    set_target_properties(check-glyphs PROPERTIES CXX_STANDARD 17 CXX_STANDARD_REQUIRED YES)
    target_link_libraries(check-glyphs PRIVATE ${CMAKE_DL_LIBS})
  endif()

  enable_testing()
  set(check_shaders "${CMAKE_CURRENT_SOURCE_DIR}/../Assets/shaders")
  string(REPEAT "x" 512 long_selector)
  add_test(NAME glyph-create-refusal COMMAND check-glyphs "${check_shaders}" "${CMAKE_CURRENT_BINARY_DIR}/studio.bin" "${long_selector}")
  set_tests_properties(glyph-create-refusal PROPERTIES
    PASS_REGULAR_EXPRESSION "GPU selector is too long" FAIL_REGULAR_EXPRESSION "Sanitizer")
  add_test(NAME glyph-partial-load COMMAND check-glyphs "${check_shaders}" "${CMAKE_CURRENT_BINARY_DIR}/missing-studio.bin")
  set_tests_properties(glyph-partial-load PROPERTIES
    PASS_REGULAR_EXPRESSION "missing-studio.bin" FAIL_REGULAR_EXPRESSION "Sanitizer")
endif()
