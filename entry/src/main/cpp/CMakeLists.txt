cmake_minimum_required(VERSION 3.4.1)
project(NextShareInput)

set(NATIVERENDER_ROOT_PATH ${CMAKE_CURRENT_SOURCE_DIR})

include_directories(${NATIVERENDER_ROOT_PATH}
                    ${NATIVERENDER_ROOT_PATH}/include)

add_library(entry SHARED napi_init.cpp)
target_compile_features(entry PRIVATE cxx_std_17)
target_link_libraries(entry PUBLIC libace_napi.z.so libohinput.so libnative_display_manager.so libhilog_ndk.z.so)
