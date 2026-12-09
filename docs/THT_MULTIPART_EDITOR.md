# Multi-part native THT editing

The native editor now retains every Product row in its original order, including
inspection flags, options, resistance expressions, variables and label metadata.
Previously only the first Product row was loaded and emitted on an edited save.

For files with multiple parts, CHỌN PART / 파트 선택 in the left navigation selects
the basic information to edit. Switching parts commits pending form input without
writing the file. Save writes all pending part edits to the original opened path.
Switching parts alone is not a content change and does not prompt to save. The
selected part remains selected after Save. A single-part file keeps its prior UI.

The editor shows Option Part in the basic information, Option in Connector,
Option PIN in PIN, and Option Dây in Dây. For files with Part options, Dây shows
the selected Option and the connected IOs for that Part. The wire column shows
the native wire option when present and otherwise indicates the Part option for
an option-dependent connection or CHUNG for a shared connection. Hiện tất cả dòng
reveals the rest of the wiring and enables row insertion and deletion. Save
writes all variants and keeps their Option values in the original THT columns.

In Production and Master, the selected Part supplies the active options.
Blank conditions are shared. A positive condition such as `A` requires that
option, while `-A` excludes it. With several positive tokens, one must match.
A matching negative token excludes the row. Tokens can be separated by spaces,
commas or semicolons. Connector and PIN conditions select active pins. Wire
conditions determine which wire connections are expected for those pins.

Regression coverage uses the supplied native three-part file on temporary copies:
byte-exact no-op save, UI editing and saving each part, hidden metadata and option
preservation, shared wire edit, runtime LoadAll compatibility, clone isolation and
rejection of tab/newline input in previously selected parts. The supplied source
is never overwritten by tests. No production database migration is involved.
