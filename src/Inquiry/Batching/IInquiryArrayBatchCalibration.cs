using System.Data.Common;

namespace Inquiry.Batching;

/// <summary>
/// Internal provider hook implemented by providers with native array binding (Oracle) so
/// <see cref="InquiryBatchCalibrator"/> can benchmark native array binding without referencing provider drivers.
/// </summary>
internal interface IInquiryArrayBatchCalibration
{
    Task<int> ExecuteCalibrationArrayBatchAsync(
        DbConnection connection,
        DbTransaction transaction,
        string commandText,
        string[] parameterNames,
        int[][] columnValues,
        CancellationToken cancellationToken);
}
