// Copyright 2016-2018 Serilog Contributors
// 
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
// 
//     http://www.apache.org/licenses/LICENSE-2.0
// 
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using Serilog.Core;
using Serilog.Events;

namespace Serilog.Sinks.BrowserHttp;

class ControlledLevelSwitch
{
    LoggingLevelSwitch? _controlledSwitch;
    LogEventLevel? _originalLevel;

    public ControlledLevelSwitch(LoggingLevelSwitch? controlledSwitch = null)
    {
        _controlledSwitch = controlledSwitch;
    }

    public bool IsActive => _controlledSwitch != null;

    public bool IsIncluded(LogEvent evt)
    {
        var controlledSwitch = _controlledSwitch;
        return controlledSwitch == null ||
            (int)controlledSwitch.MinimumLevel <= (int)evt.Level;
    }

    public void Update(LogEventLevel? minimumAcceptedLevel)
    {
        if (minimumAcceptedLevel == null)
        {
            if (_controlledSwitch != null && _originalLevel.HasValue)
                _controlledSwitch.MinimumLevel = _originalLevel.Value;

            return;
        }

        if (_controlledSwitch == null)
        {
            _originalLevel = LevelAlias.Minimum;
            _controlledSwitch = new LoggingLevelSwitch(minimumAcceptedLevel.Value);
            return;
        }

        if (!_originalLevel.HasValue)
            _originalLevel = _controlledSwitch.MinimumLevel;

        _controlledSwitch.MinimumLevel = minimumAcceptedLevel.Value;
    }
}
