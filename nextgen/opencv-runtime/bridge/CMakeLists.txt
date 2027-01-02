cmake_minimum_required(VERSION 3.16)
project(easycon_opencv_bridge CXX)

# Cross-platform build of the EasyCon OpenCV ABI-v1 bridge (see opencv-runtime/src/lib.rs).
# Requires a trusted native OpenCV >= 5 SDK (core + imgproc).
#   macOS/Linux: cmake -B build -DOpenCV_DIR=<sdk>/lib/cmake/opencv5 && cmake --build build
#   Windows:     cmake -B build -DOpenCV_DIR=<sdk>/x64/vc17/lib && cmake --build build --config Release
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

find_package(OpenCV 5 REQUIRED COMPONENTS core imgproc)

add_library(easycon_opencv SHARED bridge.cpp)
target_include_directories(easycon_opencv PRIVATE ${OpenCV_INCLUDE_DIRS})
target_link_libraries(easycon_opencv PRIVATE ${OpenCV_LIBS})
set_target_properties(easycon_opencv PROPERTIES OUTPUT_NAME "easycon_opencv")

if(APPLE)
  set_target_properties(easycon_opencv PROPERTIES PREFIX "lib"
    INSTALL_RPATH "@loader_path" BUILD_WITH_INSTALL_RPATH TRUE)
elseif(UNIX)
  set_target_properties(easycon_opencv PROPERTIES PREFIX "lib"
    INSTALL_RPATH "$ORIGIN" BUILD_WITH_INSTALL_RPATH TRUE)
endif()