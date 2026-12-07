# PONKInput

*in [Lib.laser.input](README.md)*

Receives laser frames from any PONK-compliant sender (e.g. MadMapper) over UDP.

A background listener binds to Port (default 5583) and joins the default multicast group 239.255.10.24; unicast packets to the same port are also received. Chunked frames are reassembled, checksummed, decoded in both mandatory formats (XY_F32_RGB_U8 and XY_U16_RGB) and republished as StructuredList<LaserPoint> in TiXL's ILDA-style 16-bit range.

Use Min/Max X/Y to zoom into a sub-rectangle of the laser frame.

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **Active** (Boolean) | Starts/stops the UDP listener. The thread auto-restarts if it dies from a socket error. |
| **Port** (Int32) | UDP port to listen on. Default 5583. |
| **PrintToLog** (Boolean) | Logs bind/join events, CRC mismatches and per-frame receive info. |
| **Timeout** (Single) | Seconds after which incomplete frames (with missing chunks) are discarded. |
| **ExpectedSenderId** (Int32) | Only accept frames from this sender id. 0 = accept any. Use the SenderId output to discover a sender's id. |
| **FilterSenderName** (String) | Dropdown lists the PONK streams currently arriving (sender name and source IP, from packet headers). Pick one to accept only that sender; '(any sender)' or an empty field accepts all. Streams that stop sending drop out after Timeout seconds. |
| **MinX** (Single) | Left edge of the sub-rectangle stretched to the full output. PONK coords run -1..1; default -1 = full width. |
| **MaxX** (Single) | Right edge of the displayed X range. e.g. -0.5..0.5 zooms into the middle half; outside content is clamped. |
| **MinY** (Single) | Bottom edge of displayed Y range. Default -1 = full height. |
| **MaxY** (Single) | Top edge of displayed Y range. Default 1 = full height. |

## Outputs
| Name | Type |
|---|---|
| **LaserPoints** | T3.Core.DataTypes.StructuredList |
| **StatusMessage** | System.String |
| **FrameCount** | System.Int32 |
| **SenderName** | System.String |
| **SenderId** | System.Int32 |

