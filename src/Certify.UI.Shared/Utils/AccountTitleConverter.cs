using System;
using System.Globalization;
using System.Windows.Data;
using Certify.Models;
using Certify.UI.ViewModel;

namespace Certify.UI.Utils
{
    /// <summary>
    /// Display title for an ACME account, see <see cref="AppViewModel.GetAccountDisplayTitle"/>
    /// </summary>
    public class AccountTitleConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is AccountDetails account ? AppViewModel.Current.GetAccountDisplayTitle(account) : string.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
