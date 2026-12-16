// Parses DXF off the main thread for CadPreview (dxf-viewer requires this call and nothing else at the top level).
import { DxfViewer } from 'dxf-viewer'

DxfViewer.SetupWorker()
