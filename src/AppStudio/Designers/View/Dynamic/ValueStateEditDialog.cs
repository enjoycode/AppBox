using AppBoxDesign.CodeGenerator;
using PixUI;
using PixUI.Live;

namespace AppBoxDesign;

internal sealed class ValueStateEditDialog : Dialog
{
    public ValueStateEditDialog(UIWindow? window, LiveState state)
        : base(window)
    {
        Title.Value = "State Settings";
        Width = 500;
        Height = 400;

        _state = state;
        //初始化状态
        _state.Value ??= new LivePrimitive();
        _primitive = (LivePrimitive)_state.Value;
        _isExpression = new RxProxy<bool>(() => _primitive.Source == LivePrimitiveSource.Expression,
            v => _primitive.Source = v ? LivePrimitiveSource.Expression : LivePrimitiveSource.Primitive);
        _allowNull = new RxProxy<bool>(() => _state.AllowNull, v => _state.AllowNull = v);

        _value.Value = _primitive.Value?.ToString() ?? string.Empty; //TODO: Expression to Code
    }

    private readonly LiveState _state;
    private readonly LivePrimitive _primitive;
    private readonly State<bool> _isExpression;
    private readonly State<bool> _allowNull;
    private readonly State<string> _value = string.Empty;

    protected override Widget BuildBody() => new Container
    {
        Padding = EdgeInsets.All(20),
        Child = new Form
        {
            LabelWidth = 100,
            Children =
            {
                new("Source:", new Row
                {
                    Children =
                    {
                        new Radio(_isExpression.ToReversed()),
                        new Text("Primitive"),
                        new Radio(_isExpression),
                        new Text("Expression"),
                    }
                }),
                new("AllowNull:", new Checkbox(_allowNull)),
                new("Value:", new TextInput(_value))
            }
        }
    };

    protected override ValueTask<bool> OnClosing(DialogResult result)
    {
        if (result != DialogResult.OK)
            return ValueTask.FromResult(false);

        //关闭前转换值或表达式
        if (_primitive.Source == LivePrimitiveSource.Expression)
        {
            //TODO: 根据状态类型正确处理返回类型
            var code = $"using System;static class E{{static object? M(){{return {_value.Value};}}}}";
            try
            {
                var exp = ExpressionParser.CodeToExpression(code);
                _primitive.Value = exp;
                return ValueTask.FromResult(false);
            }
            catch (Exception)
            {
                Window.NotifyWarn( "无法解析表达式");
                return ValueTask.FromResult(true);
            }
        }

        // convert string to value
        try
        {
            _primitive.Value = _state.Type switch
            {
                LiveStateType.String => _value.Value,
                LiveStateType.Int => int.Parse(_value.Value),
                LiveStateType.Float => float.Parse(_value.Value),
                LiveStateType.Double => double.Parse(_value.Value),
                LiveStateType.DateTime => DateTime.Parse(_value.Value),
                LiveStateType.DataTable => throw new InvalidOperationException(),
                _ => throw new NotImplementedException()
            };
        }
        catch (Exception e)
        {
            Window.NotifyWarn( $"无法将文本转换为指定的值: {e.Message}");
            return ValueTask.FromResult(true);
        }

        return ValueTask.FromResult(false);
    }
}