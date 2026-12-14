#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using ShareX.Localization;
using ShareX.ScreenRecordingLib;
using System;

namespace ShareX;

internal static class ScreenRecordingCursorSettings
{
    public static RecordingCursorShape GetShape(TaskSettingsCapture capture) =>
        Enum.IsDefined(capture.ScreenRecordCursorShape) ? capture.ScreenRecordCursorShape : RecordingCursorShape.System;

    public static int GetSize(TaskSettingsCapture capture) =>
        Math.Clamp(capture.ScreenRecordCursorSizePercent, RecordingOptions.MinimumCursorSizePercent, RecordingOptions.MaximumCursorSizePercent);

    public static string GetShapeLabel(RecordingCursorShape shape) => shape switch
    {
        RecordingCursorShape.Arrow => Strings.RecordingCursor_Arrow,
        RecordingCursorShape.Crosshair => Strings.RecordingCursor_Crosshair,
        RecordingCursorShape.Hand => Strings.RecordingCursor_Hand,
        _ => Strings.RecordingCursor_System
    };
}
