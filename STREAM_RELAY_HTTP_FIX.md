# Stream Relay HTTP compatibility fix

The local OSCam source endpoint on port 8001 now replies with the HTTP/1.0, `video/mpeg` header used by Enigma2 stream sources. The previous HTTP/1.1, `video/mp2t` response did not match the OSCam Stream Relay source-client behavior seen in the supplied logs.

The TS body remains a live, unbounded stream. Build with the .NET 10 SDK, then publish the UI and DVB host using the project's existing build instructions.
