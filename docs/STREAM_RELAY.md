# OSCam Stream Relay

YOURINADVB can serve the currently tuned transport stream to OSCam on the source port, then play the service URL exposed by OSCam's Stream Relay port. The service still needs a working local descrambling setup; the app does not provide CAM software or keys.

On the Access page, enable Stream Relay and set the OSCam address, relay port, and source port. Use **Import OSCam relay settings** to load the `[streamrelay]` values from an OSCam or Ncam configuration file. The import reads `stream_relay_enabled`, `stream_relay_port`, and `stream_relay_ctab`; it does not edit the selected file. Set the OSCam address and YOURINADVB source port separately if they differ from the defaults.

With a channel set to **Auto**, the app routes it through the relay when its detected CAID matches the configured list. **Always** and **Never** override that match for the selected channel. Before switching the player to the relay URL, the app checks that the relay port accepts a connection; if it does not, playback falls back to the satellite card directly. The same direct fallback is used if the source port cannot be opened.

OSCam must have Stream Relay enabled and be built with that feature. The descrambling path must also receive the service ECMs through a compatible Radegast or MD-API setup.
