cmake_minimum_required(VERSION 3.20)
project(rake_audio C CXX)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

set(EXTERNAL ${CMAKE_CURRENT_SOURCE_DIR}/../external)
add_library(rake_audio SHARED rake_audio.cpp third_party.c)
target_include_directories(rake_audio PRIVATE ${EXTERNAL}/miniaudio ${EXTERNAL}/steamaudio/include)
target_link_libraries(rake_audio PRIVATE ${EXTERNAL}/steamaudio/lib/windows-x64/phonon.lib)

# Straight into the plugin; phonon.dll is already there.
set_target_properties(rake_audio PROPERTIES RUNTIME_OUTPUT_DIRECTORY $<1:${CMAKE_CURRENT_SOURCE_DIR}/../plugin/bin>)
