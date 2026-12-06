# Build steps of the llvmnet CMake platform (Platform/LlvmNet.cmake and llvmnet.cmake), run with cmake -P:
#
#   cmake -DLLVMNET_ARCHIVE=<library> -DLLVMNET_AR=<ar> -DLLVMNET_RANLIB=<ranlib> -P llvmnet-rules.cmake -- <inputs>
#     Archives a SHARED or MODULE target from the inputs of its link rule: its objects, then every member of the static
#     libraries it links, named by path or as -l<name> found as lib<name>.a in the -L directories (-l:<file> names the
#     file). A native shared library contains the code of those static libraries, and CMake does not name them again
#     where the library is linked. Shared libraries (linked again by CMake where the library is used), the C runtime's
#     libraries, which need no archive, and other options, with the value of those that take the next argument
#     (-z relro, -Xlinker <option>), are left out.
#
#   cmake -DLLVMNET_LAUNCHER=<program> -P llvmnet-rules.cmake
#     Copies the INFO:... strings of a try_compile program's managed image into its launcher, after the command it runs.
#     check_type_size and CMake's ABI detection read such strings out of the file that try_compile produces.
if(DEFINED LLVMNET_LAUNCHER)
    if(EXISTS "${LLVMNET_LAUNCHER}.llvmnet/program.dll")
        file(STRINGS "${LLVMNET_LAUNCHER}.llvmnet/program.dll" _llvmnet_strings REGEX "INFO:")
        set(_llvmnet_text "")
        foreach(_llvmnet_string IN LISTS _llvmnet_strings)
            string(APPEND _llvmnet_text "\n# ${_llvmnet_string}")
        endforeach()
        file(APPEND "${LLVMNET_LAUNCHER}" "${_llvmnet_text}\n")
    endif()
    return()
endif()

set(_llvmnet_objects "")
set(_llvmnet_archives "")
set(_llvmnet_names "")
set(_llvmnet_directories "")
set(_llvmnet_inputs FALSE)
# The option whose value is the next argument, while that argument is read.
set(_llvmnet_option "")
math(EXPR _llvmnet_last "${CMAKE_ARGC} - 1")
foreach(_llvmnet_index RANGE ${_llvmnet_last})
    set(_llvmnet_argument "${CMAKE_ARGV${_llvmnet_index}}")
    if(NOT _llvmnet_inputs)
        if(_llvmnet_argument STREQUAL "--")
            set(_llvmnet_inputs TRUE)
        endif()
    elseif(_llvmnet_option)
        if(_llvmnet_option STREQUAL "-L")
            list(APPEND _llvmnet_directories "${_llvmnet_argument}")
        elseif(_llvmnet_option STREQUAL "-l")
            list(APPEND _llvmnet_names "${_llvmnet_argument}")
        endif()
        set(_llvmnet_option "")
    elseif(_llvmnet_argument MATCHES "^(-[LlzuehoTx]|-Xlinker|-Xclang|-mllvm|-soname|-rpath|-rpath-link|-Map|--version-script|--dynamic-list|--exclude-libs|--defsym|-framework|-target|-arch|--sysroot|-isysroot|-include)$")
        set(_llvmnet_option "${_llvmnet_argument}")
    elseif(_llvmnet_argument MATCHES "^-L(.+)$")
        list(APPEND _llvmnet_directories "${CMAKE_MATCH_1}")
    elseif(_llvmnet_argument MATCHES "^-l(.+)$")
        list(APPEND _llvmnet_names "${CMAKE_MATCH_1}")
    elseif(_llvmnet_argument MATCHES "^-" OR _llvmnet_argument MATCHES "\\.so(\\.[0-9]+)*$")
        # Options, and shared libraries.
    elseif(_llvmnet_argument MATCHES "\\.a$")
        list(APPEND _llvmnet_archives "${_llvmnet_argument}")
    elseif(NOT _llvmnet_argument STREQUAL "")
        list(APPEND _llvmnet_objects "${_llvmnet_argument}")
    endif()
endforeach()
foreach(_llvmnet_name IN LISTS _llvmnet_names)
    if(_llvmnet_name MATCHES "^:(.+)$")
        set(_llvmnet_file "${CMAKE_MATCH_1}")
        # -l:<file> of a shared library is left out, as a shared library named by path is.
        if(_llvmnet_file MATCHES "\\.so(\\.[0-9]+)*$")
            continue()
        endif()
    else()
        set(_llvmnet_file "lib${_llvmnet_name}.a")
    endif()
    foreach(_llvmnet_directory IN LISTS _llvmnet_directories)
        if(EXISTS "${_llvmnet_directory}/${_llvmnet_file}")
            list(APPEND _llvmnet_archives "${_llvmnet_directory}/${_llvmnet_file}")
            break()
        endif()
    endforeach()
endforeach()
file(REMOVE "${LLVMNET_ARCHIVE}")
execute_process(COMMAND "${LLVMNET_AR}" qc "${LLVMNET_ARCHIVE}" ${_llvmnet_objects} COMMAND_ERROR_IS_FATAL ANY)
if(_llvmnet_archives)
    list(REMOVE_DUPLICATES _llvmnet_archives)
    # llvm-ar's L modifier appends the members of an archive instead of the archive itself.
    execute_process(COMMAND "${LLVMNET_AR}" qcL "${LLVMNET_ARCHIVE}" ${_llvmnet_archives} COMMAND_ERROR_IS_FATAL ANY)
endif()
execute_process(COMMAND "${LLVMNET_RANLIB}" "${LLVMNET_ARCHIVE}" COMMAND_ERROR_IS_FATAL ANY)
