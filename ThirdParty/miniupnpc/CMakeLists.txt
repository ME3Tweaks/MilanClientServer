# File:   ThirdParty/miniupnpc/CMakeLists.txt
# Brief:  miniupnpc 2.3.5 (UPnP IGD client), vendored library sources only
# ========================================

enable_language (C)

set (MINIUPNPC_FOLDER "${CMAKE_CURRENT_SOURCE_DIR}")
set (MINIUPNPC_TARGET "miniupnpc")

set (MINIUPNPC_SOURCES
  ${MINIUPNPC_FOLDER}/src/addr_is_reserved.c
  ${MINIUPNPC_FOLDER}/src/connecthostport.c
  ${MINIUPNPC_FOLDER}/src/igd_desc_parse.c
  ${MINIUPNPC_FOLDER}/src/minisoap.c
  ${MINIUPNPC_FOLDER}/src/minissdpc.c
  ${MINIUPNPC_FOLDER}/src/miniupnpc.c
  ${MINIUPNPC_FOLDER}/src/miniwget.c
  ${MINIUPNPC_FOLDER}/src/minixml.c
  ${MINIUPNPC_FOLDER}/src/portlistingparse.c
  ${MINIUPNPC_FOLDER}/src/receivedata.c
  ${MINIUPNPC_FOLDER}/src/upnpcommands.c
  ${MINIUPNPC_FOLDER}/src/upnpdev.c
  ${MINIUPNPC_FOLDER}/src/upnperrors.c
  ${MINIUPNPC_FOLDER}/src/upnpreplyparse.c
)

add_library (${MINIUPNPC_TARGET} STATIC ${MINIUPNPC_SOURCES})
set_target_properties (${MINIUPNPC_TARGET} PROPERTIES FOLDER "ThirdParty")
source_group (TREE "${MINIUPNPC_FOLDER}" FILES ${MINIUPNPC_SOURCES})

target_compile_definitions (${MINIUPNPC_TARGET}
  PUBLIC MINIUPNP_STATICLIB
  PRIVATE _CRT_SECURE_NO_WARNINGS _WINSOCK_DEPRECATED_NO_WARNINGS _WIN32_WINNT=0x0601
  # Bounds connect/receive on a router that stops answering; upstream only sets it off Windows.
  MINIUPNPC_SET_SOCKET_TIMEOUT
)
target_include_directories (${MINIUPNPC_TARGET}
  PUBLIC ${MINIUPNPC_FOLDER}/include
  PRIVATE ${MINIUPNPC_FOLDER}/src
)
target_link_libraries (${MINIUPNPC_TARGET} PUBLIC Ws2_32.lib Iphlpapi.lib)
