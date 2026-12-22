using System;
using System.Globalization;
using System.Windows.Data;
using IBTM.Core;
using IBTM.Device;
using IBTM.Hantas;

namespace IBTM.UI;

public sealed class UiTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            ushort code when parameter is AdcStatusRegister.Alarm =>
                code == 0 ? UiText.Get("None") : AdcControllerError.Describe(code),
            Exception exception => UiText.Get(exception),
            Enum enumValue => UiText.Get(enumValue),
            string text => UiText.Get(text),
            _ => value,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
