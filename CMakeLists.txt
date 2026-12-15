cmake_minimum_required(VERSION 3.21)
project(vram_tester VERSION 0.3.0 LANGUAGES CXX)

if(NOT WIN32 OR NOT MSVC OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "Use a 64-bit Visual Studio toolchain on Windows.")
endif()
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
add_compile_options(/W4 /permissive- /utf-8 /EHsc)
add_compile_definitions(NOMINMAX WIN32_LEAN_AND_MEAN UNICODE _UNICODE)

# Compile both kernels into the executable so the tester can be copied by itself.
get_filename_component(kits "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows Kits\\Installed Roots;KitsRoot10]" ABSOLUTE)
find_program(FXC fxc HINTS
    "$ENV{WindowsSdkDir}/bin/$ENV{WindowsSDKVersion}/x64"
    "${kits}/bin/${CMAKE_VS_WINDOWS_TARGET_PLATFORM_VERSION}/x64" REQUIRED)
foreach(kernel IN ITEMS Fill Verify)
    set(header "${CMAKE_CURRENT_BINARY_DIR}/${kernel}.h")
    add_custom_command(OUTPUT "${header}"
        COMMAND "${FXC}" /nologo /WX /O3 /T cs_5_1 /E ${kernel}
            /Vn k${kernel} /Fh "${header}" "${CMAKE_CURRENT_SOURCE_DIR}/src/memory.hlsl"
        DEPENDS src/memory.hlsl VERBATIM)
    list(APPEND shaders "${header}")
endforeach()

add_library(vram-core STATIC src/gpu.cpp src/metrics.cpp src/metrics.h src/amd_metrics.h src/test_plan.h src/gpu.h ${shaders})
target_include_directories(vram-core PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
target_link_libraries(vram-core PUBLIC d3d12 dxgi gdi32)
add_executable(vram-tester src/main.cpp)
target_link_libraries(vram-tester PRIVATE vram-core)
add_library(vram-engine SHARED src/desktop.cpp)
target_link_libraries(vram-engine PRIVATE vram-core)

include(CTest)
if(BUILD_TESTING)
    add_executable(plan-tests tests/plan.cpp)
    target_include_directories(plan-tests PRIVATE src)
    add_test(NAME plan COMMAND plan-tests)
    add_test(NAME usage COMMAND vram-tester --help)
    add_test(NAME invalid-input COMMAND vram-tester --mib 0)
    set_tests_properties(invalid-input PROPERTIES WILL_FAIL TRUE)
endif()
