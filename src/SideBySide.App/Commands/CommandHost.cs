using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SideBySide.Core.Localization;

namespace SideBySide.App.Commands;

/// <summary>명령 ID → 실제 ICommand 매핑. 뷰는 ID로만 명령을 참조한다.</summary>
public sealed class CommandHost
{
    private readonly Dictionary<string, RelayCommand> _commands = [];

    public CommandHost() => Current = this;

    /// <summary>XAML 마크업 확장(<see cref="CommandExtension"/>)용.</summary>
    public static CommandHost? Current { get; private set; }

    public ICommand this[string id] => _commands.TryGetValue(id, out var c) ? c : throw new KeyNotFoundException(L.F("명령 '{0}'가 등록되지 않았습니다.", id));

    public void Register(string id, Action execute, Func<bool>? canExecute = null)
        => _commands[id] = canExecute is null ? new RelayCommand(execute) : new RelayCommand(execute, canExecute);

    public void Execute(string id)
    {
        var command = this[id];
        if (command.CanExecute(null)) command.Execute(null);
    }

    public void RaiseCanExecuteChanged()
    {
        foreach (var c in _commands.Values) c.NotifyCanExecuteChanged();
    }

    private readonly List<(UIElement Element, CommandScope Scope, List<KeyBinding> Bindings)> _bound = [];

    /// <summary>범위에 해당하는 단축키를 요소에 붙인다. 단축키를 바꾸면 <see cref="RebindAll"/>이 다시 붙인다.</summary>
    public void BindKeys(UIElement element, CommandScope scope)
    {
        var bindings = new List<KeyBinding>();
        _bound.Add((element, scope, bindings));
        AddBindings(element, scope, bindings);
    }

    /// <summary><see cref="CommandRegistry.ApplyOverrides"/> 뒤에 호출: 붙여 둔 단축키를 모두 새 표로 바꾼다.</summary>
    public void RebindAll()
    {
        foreach (var (element, scope, bindings) in _bound)
        {
            foreach (var binding in bindings) element.InputBindings.Remove(binding);
            bindings.Clear();
            AddBindings(element, scope, bindings);
        }
    }

    private void AddBindings(UIElement element, CommandScope scope, List<KeyBinding> bindings)
    {
        foreach (var def in CommandRegistry.All)
        {
            if (def.Scope != scope || def.Key == Key.None || !_commands.ContainsKey(def.Id)) continue;
            try
            {
                var command = IsAltGrChord(def.Modifiers) ? new TextInputGuard(this[def.Id]) : this[def.Id];
                var binding = new KeyBinding(command, def.Key, def.Modifiers);
                element.InputBindings.Add(binding);
                bindings.Add(binding);
            }
            catch (NotSupportedException)
            {
                // 사용할 수 없는 조합은 건너뛴다
            }
        }
    }

    /// <summary>Ctrl+Alt(Shift 포함 가능) 조합: AltGr가 Ctrl+Alt로 들어오는 자판(독일어 등)에서 글자 입력과 겹친다.</summary>
    internal static bool IsAltGrChord(ModifierKeys modifiers)
        => modifiers.HasFlag(ModifierKeys.Control) && modifiers.HasFlag(ModifierKeys.Alt) && !modifiers.HasFlag(ModifierKeys.Windows);

    /// <summary>키보드 포커스가 글자를 입력받는 곳(입력란·암호란·편집 가능한 콤보)인지.</summary>
    internal static bool IsTextInput(object? focused) => focused switch
    {
        TextBoxBase or PasswordBox => true,
        ComboBox { IsEditable: true } => true,
        _ => false,
    };

    /// <summary>
    /// 입력란에 포커스가 있으면 실행하지 않는(= 키를 처리하지 않는) 단축키 명령.
    /// 실행할 수 없는 단축키는 키 입력을 가로채지 않으므로 AltGr+7 같은 글자가 그대로 입력된다.
    /// </summary>
    internal sealed class TextInputGuard(ICommand inner) : ICommand
    {
        public ICommand Inner { get; } = inner;

        public event EventHandler? CanExecuteChanged
        {
            add => Inner.CanExecuteChanged += value;
            remove => Inner.CanExecuteChanged -= value;
        }

        public bool CanExecute(object? parameter) => !IsTextInput(Keyboard.FocusedElement) && Inner.CanExecute(parameter);

        public void Execute(object? parameter) => Inner.Execute(parameter);
    }
}
