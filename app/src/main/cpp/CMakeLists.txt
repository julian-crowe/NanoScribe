cmake_minimum_required(VERSION 3.22.1)
project(tinyasr_jni LANGUAGES C CXX)

set(TINYASR_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../../../../third_party/tinyasr")
set(TINYASR_LIB "${CMAKE_CURRENT_SOURCE_DIR}/../jniLibs/${ANDROID_ABI}/libtinyasr.a")
set(LLAMA_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../../../../third_party/llama.cpp")

add_library(tinyasr STATIC IMPORTED)
set_target_properties(tinyasr PROPERTIES
    IMPORTED_LOCATION "${TINYASR_LIB}"
)

# Build llama.cpp purely as minimal offline static libraries (zero network / zero OpenMP / zero tools)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(GGML_NATIVE OFF CACHE BOOL "" FORCE)
set(GGML_OPENMP OFF CACHE BOOL "" FORCE)
set(GGML_LLAMAFILE OFF CACHE BOOL "" FORCE)
set(LLAMA_CURL OFF CACHE BOOL "" FORCE)
set(LLAMA_OPENSSL OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_COMMON OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_TOOLS OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_EXAMPLES OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_SERVER OFF CACHE BOOL "" FORCE)

add_subdirectory("${LLAMA_ROOT}" "${CMAKE_CURRENT_BINARY_DIR}/llama_build" EXCLUDE_FROM_ALL)

add_library(tinyasr_jni SHARED
    tinyasr_jni.cpp
    llama_polish_jni.cpp
)

target_include_directories(tinyasr_jni PRIVATE
    "${TINYASR_ROOT}/include"
    "${LLAMA_ROOT}/include"
    "${LLAMA_ROOT}/ggml/include"
)

target_link_libraries(tinyasr_jni
    tinyasr
    llama
    ggml
    log
    m
    dl
)
