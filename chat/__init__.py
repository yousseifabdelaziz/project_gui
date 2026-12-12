"""A small threaded TCP chat and file-transfer system.

The package is split into small modules:

* :mod:`chat.config` -- default limits and runtime settings
* :mod:`chat.protocol` -- length-prefixed JSON/binary frame codec
* :mod:`chat.messages` -- message types, validation, and constructors
* :mod:`chat.hub` -- thread-safe client registry and broadcast fan-out
* :mod:`chat.files` -- server-side upload spool and file catalog
* :mod:`chat.server` -- listening socket, sessions, and dispatch
* :mod:`chat.client` -- threaded client library with upload/download helpers
* :mod:`chat.cli` -- interactive terminal client with a prompt-safe console

Only the Python standard library is required.
"""

__version__ = "0.1.0"

__all__ = ["__version__"]
