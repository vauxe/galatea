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
