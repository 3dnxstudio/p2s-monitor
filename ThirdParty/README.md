# Third-party components

- **Bambu Bar** (MIT). The RTSP client, RTP handling, event delivery, and public certificates come from [revision 177a8d4](https://github.com/clever-mechanisms/bambu-bar/tree/177a8d4c5ddcaa8307326aa5d635c6952b6f9e4f). P2S Monitor adapts the client for the P2S and validates the printer’s identity and certificate before authenticating to RTSPS. [Bambu Bar license](BambuBar/LICENSE)
- **MQTTnet 5.2.0.1603** (MIT). The NuGet package handles the MQTT connection, subscription, and command publishing. [MQTTnet license](MQTTnet/LICENSE)
- **FFmpeg** decodes video when a local installation is available. The executable is installed separately, for example by Bambu Studio.
