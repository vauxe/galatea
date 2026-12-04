cmake_minimum_required(VERSION 3.20)
project(GalateaSQLite LANGUAGES C)

set(archive "${CMAKE_CURRENT_BINARY_DIR}/sqlite-amalgamation-3530400.zip")
file(DOWNLOAD "https://www.sqlite.org/2026/sqlite-amalgamation-3530400.zip" "${archive}"
  TLS_VERIFY ON TIMEOUT 300
  EXPECTED_HASH SHA256=1e71ddf93849c6a6ecf58b827c0692073d2dd7ee40196158068f7b29f422e87d)
file(SHA3_256 "${archive}" sha3)
if(NOT sha3 STREQUAL "628a44cfe82c66aed1ccbbe85a562d2e33ebe64b3288981ed76285612227934e")
  message(FATAL_ERROR "SQLite amalgamation SHA3-256 mismatch")
endif()
file(ARCHIVE_EXTRACT INPUT "${archive}" DESTINATION "${CMAKE_CURRENT_BINARY_DIR}")

set(amalgamation "${CMAKE_CURRENT_BINARY_DIR}/sqlite-amalgamation-3530400")
add_library(e_sqlite3 STATIC "${amalgamation}/sqlite3.c" stubs.c)
target_include_directories(e_sqlite3 PRIVATE "${amalgamation}")
target_compile_definitions(e_sqlite3 PRIVATE
  SQLITE_DEFAULT_FOREIGN_KEYS=1 SQLITE_DQS=0 SQLITE_LIKE_DOESNT_MATCH_BLOBS
  SQLITE_ENABLE_COLUMN_METADATA SQLITE_ENABLE_FTS3 SQLITE_ENABLE_FTS3_PARENTHESIS
  SQLITE_ENABLE_FTS4 SQLITE_ENABLE_FTS5 SQLITE_ENABLE_GEOPOLY SQLITE_ENABLE_MATH_FUNCTIONS
  SQLITE_ENABLE_PREUPDATE_HOOK SQLITE_ENABLE_RTREE SQLITE_ENABLE_SESSION SQLITE_ENABLE_SNAPSHOT)
set_target_properties(e_sqlite3 PROPERTIES POSITION_INDEPENDENT_CODE ON)
install(TARGETS e_sqlite3 ARCHIVE DESTINATION .)

enable_testing()
add_executable(check-sqlite-native ../../../tests/check-sqlite-native.c)
target_include_directories(check-sqlite-native PRIVATE "${amalgamation}")
target_link_libraries(check-sqlite-native PRIVATE e_sqlite3)
if(UNIX)
  find_package(Threads REQUIRED)
  target_link_libraries(check-sqlite-native PRIVATE Threads::Threads m ${CMAKE_DL_LIBS})
endif()
add_test(NAME static-provider COMMAND check-sqlite-native)
