# Managed dialog action inventory

Companion to the [UI workflow contract](user-interface-workflows.md#managed-dialog-action-ordering),
arc #119. D2 audited the production application and UI projects, including
the Dialogs directory (not all of its classes are dialogs), all Window
subclasses/constructors (including target-typed new), Show/ShowDialog call
sites, XAML, button containers, IsDefault/IsCancel, focus and keyboard paths.
There are no additional multi-action closure footers in the audited
inline/nested windows. No XAML-defined Window or explicit footer TabIndex
overrides were found. All multi-action rows retain original Button instances;
the shared semantic ordering supplies their normal tab order.

| Managed dialog surface | Semantic roles (not physical order) | Migration / existing behaviour |
| --- | --- | --- |
| ConfirmDialog | confirm Accept; Cancel Cancel | D1; confirm default, Cancel/Escape |
| ErrorMessageDialog (Yes/No; OK/Cancel) | Yes/OK Accept; No/Cancel Cancel | D1; negative is both keyboard default and cancel |
| IrreversibleSampleOperationDialog (Trim; Convert, both persistence variants) | Trim/Convert Accept; Cancel Cancel | D1; explicit safe Cancel focus and Enter/Escape |
| UnsavedChangesDialog / UnsavedChangesDialogActions | Yes Accept; No Discard; Cancel Cancel | D2; Save/Discard/Cancel result bound to button identity, nullable close interpreted as cancellation |
| UnsavedScriptSourceDialog (source and source + release limit) | Save Accept; Discard Discard; Cancel Cancel | D2; applies source to song, not save-to-disk |
| UnsavedToneChangesDialog | Update Tone Accept; Discard Changes Discard; Cancel Cancel | D2; staged tone transaction |
| JsonPathModeDialog | Relative paths Accept; Absolute paths Alternate; Cancel Cancel | D2; default follows preference independently; close/null aborts |
| SampleImportModeDialog | Add As Copy Accept; Add As Link Alternate; Cancel Cancel | D2; only portable fallback, no import in prompt |
| SampleAssetRecoveryDialog | Choose File Alternate; Search Folder Alternate; Cancel Cancel | D2; Cancel initially focused and IsCancel, no global IsDefault; lookup actions retain declaration order, Cancel first on GNOME and last elsewhere; choice only, staged loader validates replacement |
| TextPromptDialog | OK Accept; Cancel Cancel | D2; opened textbox focus/selection; trimmed nonempty input |
| PatternNoteEditorDialog | Apply Accept; Cancel Cancel | D2; Mixdown checkbox Enter route retained |
| NativePatternEffectEditorDialog (edit/creation) | Apply/Insert Accept; Cancel Cancel | D2; managed editor despite name; field-specific Enter and Primary+Enter retained |
| AudioOutputSettingsDialog | Apply Accept; Cancel Cancel | D2; closes with configuration; shared header/row grid and numeric Edit chain accelerators; nested speaker editor inherits policy |
| InstrumentFilterDialog | OK Accept; Cancel Cancel | D2; original DockPanel and footer margin; ordinary close/OK validates and accepts; OK is fallback default outside local Apply scope (plain Enter from stage list explicitly routes to validated OK), custom Escape cancels; history menu retained |
| SpeakerFilterChainDialog | Apply chain Accept; Cancel Cancel | D2; multiline Return and parsing/error behavior retained; Cancel is IsCancel; help scrolls to keep footer accessible |
| SampleConversionDialog | OK Accept; Cancel Cancel | D2; disabled OK remains in place; async preparation/audition unchanged; focused format list Enter accepts only a ready candidate. Test and Group/VBR/CBR/bitrate controls are content |
| SampleImportSelectionDialog | Import selected Accept; Cancel Cancel | D2; original selection group/grid, Select all/none are content |
| FmSynthImportSelectionDialog | Import selected Accept; Cancel Cancel | D2; existing grid and selection group; opens nested editable plan; disabled without destination |
| FmSynthImportPlanPreviewDialog (commit and preview-only) | Reset to defaults Reset; Import Accept; Cancel/Close preview Cancel | D2; original four-row Grid; preview-only disabled Import remains in place; grid cell actions/name editor are content |

D2 policy-injectable internal constructors share the ordinary production
construction path; the public entry points resolve Current. Nested FM plan
and speaker editor inherit their parent dialog's resolved policy.
GNOME and macOS share the same Accept/Cancel binary order but can differ for three or more
actions: GNOME puts Cancel first, macOS adjacent to Accept. See the
[role matrix](user-interface-workflows.md#managed-dialog-action-ordering).

D2 corrective continuation standardizes common captions and distinct
mnemonics, including the previously ambiguous Copy/Cancel and File/Folder
pairs. Decision-only prompts explicitly focus their default; editor focus
and special keyboard contracts remain independent of visual order. The
graph-aware plan sizes the enabled Import action separately from its longer
disabled preview-only caption. Repeated cell actions in the graph plan and
embedded editor controls retain row-local keyboard traversal; they do not
register overlapping window-wide mnemonics.

## Intentional exclusions

| Window / path | Disposition and reason |
| --- | --- |
| ErrorMessageDialog (acknowledgement) | Single OK, both IsDefault and IsCancel. D1 kept standalone button. |
| SampleEditorDialog | Single Close footer; region Reset, Trim, Convert, natural loop, audition, Relink, Move and Check & Accept Updated File are editor content operations. Its nested prompts use the corresponding audited dialogs. |
| ExportProgressDialog (MainWindow export) | Modeless progress surface, single Cancel; cancellation/close handler and progress controls unchanged. |
| SampleRetentionNoticeDialog | Single OK acknowledgement; original-path reveal is an inline nonclosing link, not a footer action. Nested errors dispatch through MessageBox. |
| FmSynthImportPlanPreviewDialog.ShowImportErrorAsync inline Window | Single Return to plan acknowledgement, initially focused; Enter, Escape, Space, Alt+R return to the existing plan. Preserves nested ownership and validation diagnostic; no reordering. |
| MainWindow | Main application workspace, menus, pane and inline editor controls are not dialog actions. Calls for object name, save prompts, deletion/recovery/import/export, settings and Sample editor use audited classes. |
| MainWindow.ShowRuntimeDiagnostics inline Window | Modeless runtime diagnostics tool; Clear is a nonclosing list operation. No choice footer. |
| FmSynthEditorControl.OpenSharedInstrumentVolumeEditor inline Window | Modeless definition editor with history/menu Close; no dialog action row. Its name/dirty-source prompts use audited classes. |
| FmSynthEditorControl.OpenSharedFilterEditor inline Window | Modeless definition editor; inline stage actions/history/menu Close are content operations, not a modal footer. |
| StartupSplashWindow (App) | Splash/status display; no multi-action closure footer. |
| InstrumentEditorControl / ScriptInstrumentEditorControl | Embedded editors, their modal Filter and staged-tone prompts use InstrumentFilterDialog and UnsavedToneChangesDialog above. |
| PatternEditorControl | Embedded grid and effects tools, calls ConfirmDialog, PatternNoteEditorDialog and NativePatternEffectEditorDialog; no additional inline Window. |
| MessageBox | Windows MessageBoxW native buttons untouched; managed fallback dispatches to ErrorMessageDialog (including both confirmations). |
| WindowsCommonItemDialog, WindowsNativeOpenDialog, WindowsNativeSaveDialog, NativeSaveDialogSession | Native Common Item dialog, filter/callback/session plumbing; no managed action footer. |
| MacNativeFileDialog, MacOpenPanelInterop, MacImportFilter, MacSaveCorrection | Native AppKit sheets, native accessory selectors and correction/interop helpers; no managed closure footer. |
| LinuxPortalOpenDialog, LinuxPortalParentLease | Desktop portal/owner plumbing; native desktop orders its own controls. |
| SongSaveFilePicker, SampleImportPicker | Native/StorageProvider selection and fallback dispatch; the managed JSON path/import-mode choices above are migrated; native file/folder selection, filters and native accessory controls are not. |
| FmSynthImportGridAdapter | Presentation/selection adapter for the plan's content grid, not a separate dialog. |

Physical window-manager qualification remains distinct from deterministic
headless layout and result tests. Inaccessible native-fallback cases do not
justify introducing hazardous file/storage fixtures. D3 integrates physical
coverage; issues #133, #134 and #135 are outside this contract.

The D2 baseline Speaker Filter Chain editor had help-text overflow at its
absolute minimum (600 × 380 DIPs). The corrective continuation makes the
catalogue help independently scrollable and bounds its height so the footer
fits at the minimum. Normal-height and minimum-height geometry remain
qualified across all five policies.
