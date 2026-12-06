# Native bridge between the llvmnet compiler and LLVM. scripts/build-native.sh compiles these sources
# directly on Linux; this file describes the same build for hosts without llvm-config.
cmake_minimum_required(VERSION 3.20)
project(llvmnet_llvm LANGUAGES CXX)
# LLVM's package version file only accepts exact versions, so check the major version explicitly.
find_package(LLVM REQUIRED CONFIG)
if(NOT LLVM_VERSION_MAJOR EQUAL 22)
  message(FATAL_ERROR "llvmnet requires LLVM 22; found ${LLVM_PACKAGE_VERSION} in ${LLVM_DIR}")
endif()
add_library(llvmnet-llvm SHARED constants.cpp linker.cpp abi.cpp fp.cpp vectors.cpp objects.cpp)
set_target_properties(llvmnet-llvm PROPERTIES CXX_STANDARD 17 CXX_STANDARD_REQUIRED ON POSITION_INDEPENDENT_CODE ON)
target_include_directories(llvmnet-llvm SYSTEM PRIVATE ${LLVM_INCLUDE_DIRS})
# LLVM_DEFINITIONS is one string of -D flags, not a list (review 1.7).
separate_arguments(llvmnet_llvm_definitions NATIVE_COMMAND "${LLVM_DEFINITIONS}")
target_compile_definitions(llvmnet-llvm PRIVATE ${llvmnet_llvm_definitions})
if(NOT LLVM_ENABLE_RTTI)
  target_compile_options(llvmnet-llvm PRIVATE $<IF:$<CXX_COMPILER_ID:MSVC>,/GR-,-fno-rtti>)
endif()
# The compiler calls LLVM's C API in the LLVM library itself, so the bridge must use that copy of LLVM: the shared
# library when LLVM was built as one, as llvm-config --libs links it, and the component libraries otherwise.
if(LLVM_LINK_LLVM_DYLIB)
  target_link_libraries(llvmnet-llvm PRIVATE LLVM)
else()
  llvm_map_components_to_libnames(llvmnet_llvm_libraries core bitreader bitwriter irreader linker object passes codegen demangle)
  target_link_libraries(llvmnet-llvm PRIVATE ${llvmnet_llvm_libraries})
endif()
